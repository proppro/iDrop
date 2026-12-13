using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Luma;

// Test sessions are explicitly requested, never persisted or started on login.
// No tunnel address, pairing fragment or traffic is logged to disk.
internal sealed class QuickTunnel:IDisposable {
    // Closing this job terminates only the tunnel process we started,
    // including when the user ends iDrop via Task Manager.
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeFileHandle CreateJobObject(IntPtr attributes,IntPtr name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job,int type,byte[] data,uint size);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job,SafeProcessHandle child);
    SafeFileHandle? job;
    Process? process;
    public string Protocol {get;private set;}="unknown";
    public string Phase {get;private set;}="launch";
    static string Classify(string line){
        var match=Regex.Match(line,@"(?i)\b(401|403|429|5[0-9]{2}|1033|1003|1015|1020|timeout|timed out|proxyconnect|forbidden|unmarshal|refused|network is unreachable|EOF|handshake|lookup|certificate|flag provided but not defined|blocked|access denied|reset by peer|panic|Unauthorized|configuration|too many requests|unable to resolve|invalid character)\b");
        if(match.Success)return match.Value;
        return "";
    }
    readonly CancellationTokenSource lifetime=new();
    public async Task<string> Start(int port,Action ended,DateTimeOffset? until) {
        var exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"cloudflared","cloudflared.exe");
        if(!File.Exists(exe))
            exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"cloudflared","cloudflared-windows-amd64.exe");
        var start=new ProcessStartInfo(exe){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true
        };
        foreach(var arg in new[]{"tunnel","--no-autoupdate","--protocol","http2","--url","http://127.0.0.1:"+port})
            start.ArgumentList.Add(arg);
        var child=process=new Process{StartInfo=start,EnableRaisingEvents=true};
        var found=new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Read(object _,DataReceivedEventArgs e){
            if(e.Data==null)return;
            var match=Regex.Match(e.Data,@"https://[a-z0-9-]+\.trycloudflare\.com\b");
            if(match.Success){Phase="discovery";found.TrySetResult(match.Value);}
            string code=Classify(e.Data);
            if(code!="")Phase=(found.Task.IsCompletedSuccessfully?"edge ":"request ")+code;
            else if(e.Data.Contains("Requesting new quick tunnel"))Phase="request";
            if(e.Data.Contains("Registered tunnel connection")){
                Phase="connected";
                if(e.Data.Contains("protocol=quic"))Protocol="quic";
                if(e.Data.Contains("protocol=http2"))Protocol="http2";
                registered.TrySetResult();
            }
        }
        child.ErrorDataReceived+=Read;
        child.OutputDataReceived+=Read;
        child.Exited+=(_,_)=>{
            found.TrySetCanceled();registered.TrySetCanceled();
            if(!lifetime.IsCancellationRequested)ended();
        };
        job=CreateJobObject(IntPtr.Zero,IntPtr.Zero);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on Windows x64, LimitFlags at 16.
        var limits=new byte[144];
        BitConverter.GetBytes(0x2000).CopyTo(limits,16);
        if(job.IsInvalid||!SetInformationJobObject(job,9,limits,(uint)limits.Length))
            throw new InvalidOperationException();
        Phase="started";
        child.Start();
        if(!AssignProcessToJobObject(job,child.SafeHandle))throw new InvalidOperationException();
        child.BeginErrorReadLine();child.BeginOutputReadLine();
        // Never keep a pending connection attempt alive past the trial deadline.
        using var startup=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        if(until.HasValue){
            var remaining=until.Value-DateTimeOffset.UtcNow;
            if(remaining<=TimeSpan.Zero)throw new TimeoutException();
            startup.CancelAfter(remaining);
        }
        await Task.WhenAll(found.Task,registered.Task).WaitAsync(TimeSpan.FromSeconds(55),startup.Token);
        var duration=TimeSpan.FromHours(2);
        if(until.HasValue){
            var remaining=until.Value-DateTimeOffset.UtcNow;
            if(remaining<=TimeSpan.Zero)throw new TimeoutException();
            if(remaining<duration)duration=remaining;
        }
        _=Expire(ended,duration);
        return await found.Task;
    }
    async Task Expire(Action ended,TimeSpan duration){
        try{await Task.Delay(duration,lifetime.Token);ended();}
        catch(OperationCanceledException){}
    }
    public void Dispose(){
        lifetime.Cancel();
        try{if(process is {HasExited:false})process.Kill();}catch{}
        job?.Dispose();job=null;
        process?.Dispose();process=null;
    }
}
