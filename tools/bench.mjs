// Run with Node 22+ on Windows. Only the test receiver listens on 127.0.0.1:49183.
import { spawn, execFileSync } from 'node:child_process'
import { createCipheriv, createDecipheriv, createHash, randomBytes } from 'node:crypto'
import { createReadStream } from 'node:fs'
import { copyFile, mkdtemp, writeFile, unlink, rm } from 'node:fs/promises'
import { createInterface } from 'node:readline'
import { join, resolve } from 'node:path'
import { tmpdir } from 'node:os'
import { once } from 'node:events'
import assert from 'node:assert/strict'

const src = resolve(process.argv[2] ?? '.')
const dotnet = process.env.IDROP_DOTNET || 'dotnet'
const root = await mkdtemp(join(process.env.IDROP_TEMP || tmpdir(), 'idrop-bench-'))
const out = join(root, 'app')
const block = 2 * 1024 * 1024
const count = Number(process.argv[3] ?? 64)
assert(Number.isInteger(count) && count >= 1 && count <= 2048)

// Compile the supplied receiver unchanged. The sender lives in another process,
// so only allocations by the receiver (including Kestrel and file I/O) count.
async function build() {
  for (const name of ['Paths.cs','Receiver.cs','phone.html','cipher.js','qr-reader.js'])
    await copyFile(join(src,name),join(root,name))
  for(const file of ['LocalName.cs','routes.js','PhonePage.cs','transfer.js','IncomingFile.cs']){
    try { await copyFile(join(src,file),join(root,file)) }
    catch(e) { if(e.code!=='ENOENT')throw e }
  }
  await writeFile(join(root,'Bench.csproj'), `<Project Sdk="Microsoft.NET.Sdk">
    <PropertyGroup><TargetFramework>net8.0-windows</TargetFramework>
      <UseWPF>true</UseWPF><OutputType>Exe</OutputType><DisableWinExeOutputInference>true</DisableWinExeOutputInference>
      <Nullable>enable</Nullable><NuGetAudit>false</NuGetAudit></PropertyGroup>
    <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/>
      <EmbeddedResource Include="phone.html;*.js" /></ItemGroup>
  </Project>`)
  await writeFile(join(root,'Program.cs'), `using System;
using Luma;
Config.Testing = true;
var config = Config.Load();
var receiver = new Receiver(config, p => p.Decision.TrySetResult(true));
await receiver.Start();
try {
    Console.WriteLine(receiver.Link);
    while (Console.ReadLine() == "start") {
        long start = GC.GetTotalAllocatedBytes(true);
        Console.WriteLine("ready");
        if (Console.ReadLine() != "end") break;
        Console.WriteLine(GC.GetTotalAllocatedBytes(true) - start);
    }
} finally { await receiver.Stop(); }`)
  execFileSync(dotnet,['publish','-c','Release','-o',out,'--nologo','-v:q'],{cwd:root,stdio:'inherit'})
}

function seal(key, bytes, context) {
  const iv = randomBytes(12)
  const c = createCipheriv('aes-256-gcm',key,iv)
  c.setAAD(Buffer.from(context))
  return Buffer.concat([iv,c.update(bytes),c.final(),c.getAuthTag()])
}
function open(key, body, context) {
  const c = createDecipheriv('aes-256-gcm',key,body.subarray(0,12))
  c.setAAD(Buffer.from(context))
  c.setAuthTag(body.subarray(-16))
  return JSON.parse(Buffer.concat([c.update(body.subarray(12,-16)),c.final()]))
}
async function run() {
  const child=spawn(dotnet,[join(out,'Bench.dll')],{stdio:['pipe','pipe','inherit'],windowsHide:true})
  const exit=once(child,'exit')
  const lines=createInterface({input:child.stdout})[Symbol.asyncIterator]()
  const line=async()=>{const r=await lines.next();assert(!r.done,'receiver exited');return r.value}
  try {
    const [url,fragment]=(await line()).split('#')
    assert.equal(url,'http://127.0.0.1:49183/')
    const key=Buffer.from(fragment.split('&')[0],'hex')
    async function send(route,body,headers={}) {
      const r=await fetch(url+route,{method:'POST',body,headers,signal:AbortSignal.timeout(30000)})
      assert.equal(r.status,200,route)
      return Buffer.from(await r.arrayBuffer())
    }
    // The same non-compressible input and request sizes for every pass.
    const data=Buffer.alloc(block)
    for(let n=0;n<block;n+=32)createHash('sha256').update(String(n)).digest().copy(data,n)
    const totals=[]
    for(const phase of ['cold','warm1','warm2','warm3']) {
      const name=phase+'.bin', size=block*count
      const offer=seal(key,Buffer.from(JSON.stringify({name,size})),'/offer')
      const expected=createHash('sha256')
      child.stdin.write('start\n')
      assert.equal(await line(),'ready')
      const start=performance.now()
      const {session}=open(key,await send('offer',offer),'reply/'+offer.subarray(0,12).toString('hex').toUpperCase())
      for(let i=0;i<count;i++) {
        data.writeUInt32LE(i)
        expected.update(data)
        const chunk=seal(key,data,'chunk/'+session+'/'+i)
        const reply=await send('chunk',chunk,{'X-Transfer':session,'X-Index':String(i)})
        assert.equal(open(key,reply,'ok/'+session+'/'+i).done,(i+1)*block)
      }
      const ms=Math.round(performance.now()-start)
      child.stdin.write('end\n')
      const allocated=Number(await line())
      assert(Number.isSafeInteger(allocated)&&allocated>0)
      const file=join(out,'qa','Received',name)
      const actual=createHash('sha256')
      for await(const part of createReadStream(file))actual.update(part)
      const digest=actual.digest('hex')
      assert.equal(digest,expected.digest('hex'))
      await unlink(file)
      if(phase!=='cold')totals.push(allocated)
      console.log(JSON.stringify({phase,size,allocated,ms,digest}))
    }
    console.log('Warm median allocated bytes:',totals.sort((a,b)=>a-b)[1])
  } finally {
    child.stdin.end()
    await exit
  }
}
try { await build(); await run() } finally { await rm(root,{recursive:true,force:true}) }
