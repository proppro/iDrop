using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Luma;

// A transfer owns one staging file. Only a successful move makes it visible
// under the requested name. Every other exit path disposes the partial file.
internal sealed class IncomingFile : IDisposable {
    private readonly FileStream stream;
    private readonly string folder;
    private bool committed;

    public IncomingFile(string destination, long size) {
        folder = Directory.CreateDirectory(destination).FullName;
        var drive = new DriveInfo(Path.GetPathRoot(folder)!);
        if (drive.AvailableFreeSpace < Math.Max(size, 0) + 32L * 1024 * 1024)
            throw new IOException("磁盘空间不足");
        var staging = Path.Combine(folder, ".idrop-" + Guid.NewGuid().ToString("N") + ".partial");
        stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token) =>
        stream.WriteAsync(data, token);

    public async Task<string> Commit(string name, CancellationToken token) {
        await stream.FlushAsync(token);
        stream.Dispose();
        if (OperatingSystem.IsWindows()) {
            try {
                File.WriteAllText(stream.Name + ":Zone.Identifier",
                    "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
            } catch (IOException) { /* Some filesystems have no alternate streams. */ }
        }
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (int n = 0; n < 1000; n++) {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(folder, n == 0 ? name : $"{stem} ({n}){extension}");
            try {
                File.Move(stream.Name, target, overwrite: false);
                committed = true;
                return target;
            } catch (IOException) when (File.Exists(target) || Directory.Exists(target)) { }
        }
        throw new IOException("同名文件过多");
    }

    public void Dispose() {
        try { stream.Dispose(); } catch (IOException) { }
        if (committed) return;
        try { File.Delete(stream.Name); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
