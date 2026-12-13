import {readFile,readdir} from "node:fs/promises"
import {join} from 'node:path'
import assert from 'node:assert/strict'
import {randomBytes} from 'node:crypto'
import {request} from 'node:http'
import {once} from 'node:events'
const dir=process.argv[2], dest=join(dir,'Received')
const [url,token]=(await readFile(join(dir,'local-test-link'),'utf8')).split('#')
assert.equal(url,'http://127.0.0.1:49183/')
const base=url.slice(0,-1)
globalThis.window=globalThis
await import('./cipher.js')
const key=Buffer.from(token.split('&')[0],'hex')
function seal(data,ctx){
 const iv=randomBytes(12)
 return Buffer.concat([iv,gcm(key,iv,Buffer.from(ctx)).encrypt(data)])
}
function unseal(data,ctx){
 return JSON.parse(Buffer.from(gcm(key,data.subarray(0,12),Buffer.from(ctx)).decrypt(data.subarray(12))).toString())
}
async function post(path,obj,status=200){
 const body=seal(Buffer.from(JSON.stringify(obj)),path)
 const r=await fetch(base+path,{method:'POST',body})
 assert.equal(r.status,status,path)
 assert.equal(r.headers.get('cache-control'),'no-store')
 if(!r.ok||path=='/cancel')return
 return unseal(Buffer.from(await r.arrayBuffer()),'reply/'+body.subarray(0,12).toString('hex').toUpperCase())
}
const compressed=await fetch(url,{headers:{'accept-encoding':'gzip'}})
const page=await compressed.text()
assert.equal(compressed.headers.get('content-encoding'),'gzip')
assert.equal(compressed.headers.get('cache-control'),'private, no-cache')
const etag=compressed.headers.get('etag')
assert(etag)
const unchanged=await fetch(url,{headers:{'accept-encoding':'gzip','if-none-match':etag}})
assert.equal(unchanged.status,304)
assert.equal(await unchanged.text(),'')
const plain=await fetch(url,{headers:{'accept-encoding':'gzip;q=0','if-none-match':etag}})
assert.equal(plain.status,200)
assert.equal(plain.headers.get('content-encoding'),null)
assert.equal(await plain.text(),page)
assert(!page.includes('/*TRANSFER*/') && page.includes('createTransfer'))
for(const code of page.matchAll(/<script>([\s\S]*?)<\/script>/g)){new Function(code[1])}
assert(!page.includes(token))
assert.equal((await fetch(base+'/hello',{method:'POST',body:Buffer.alloc(40)})).status,403)
assert.equal((await fetch(base+'/s/wrong',{method:'POST',body:'hello'})).status,403)
const info=await post('/hello',{})
assert(info.pc && info.shortcut && info.code && token.endsWith('&code='+info.code))
console.log('PASS page, authenticated session, invalid credentials')
const stamp=Date.now()
await post('/offer',{name:'reject.jpg',size:5},409)
await post('/offer',{name:'large.mov',size:4294967297},413)
const name=stamp+'-蓝色星球.jpg'
const data=randomBytes(5*1024*1024+81)
async function chunk(session,i,raw,expected=200,tamper=false){
 const buf=seal(raw,'chunk/'+session+'/'+i)
 if(tamper)buf[17]^=4
 let r=await fetch(base+'/chunk',{method:'POST',headers:{'X-Transfer':session,'X-Index':String(i)},body:buf})
 assert.equal(r.status,expected,'chunk')
 if(r.ok)assert.equal(unseal(Buffer.from(await r.arrayBuffer()),'ok/'+session+'/'+i).done,i*2097152+raw.length)
}
for(const trial of [name,name]){
 const offer=await post('/offer',{name:'../'+trial,size:data.length})
 for(let i=0;i<3;i++)await chunk(offer.session,i,data.subarray(i*2097152,(i+1)*2097152))
}
assert.deepEqual(await readFile(join(dest,name)),data)
assert.deepEqual(await readFile(join(dest,name.replace('.jpg',' (1).jpg'))),data)
console.log('PASS accept, refusal, limit, traversal, duplicate names, 5 MB + 81 bytes intact')
const a=await post('/offer',{name:'interrupted.jpg',size:15})
await post('/offer',{name:'busy.bin',size:8},409)
await chunk(a.session,0,Buffer.alloc(15),403,true)
await post('/cancel',a)
for(let k=0;k<50;k++){
 if(!(await readdir(dest)).some(n=>n.endsWith('.partial')))break
 await new Promise(r=>setTimeout(r,25))
}
assert(!(await readdir(dest)).some(n=>n.endsWith('.partial')||n=='interrupted.jpg'||n=='reject.jpg'))
console.log('PASS cancellation, corruption, concurrent request, temporary cleanup')
const fd=new FormData()
fd.append('file',new Blob([data]),name.replace('.jpg','.pdf'))
const r=await fetch(info.shortcut,{method:'POST',body:fd})
assert.equal(r.status,200,await r.text())
assert.deepEqual(await readFile(join(dest,name.replace('.jpg','.pdf'))),data)
const r2=await fetch(info.shortcut,{method:'POST',body:data.subarray(0,500),headers:{'Content-Type':'application/octet-stream','X-Filename':'test-'+stamp+'.exe'}})
assert.equal(r2.status,200)
assert.deepEqual(await readFile(join(dest,'test-'+stamp+'.exe.blocked')),data.subarray(0,500))
console.log('PASS shortcut multipart, raw POST, executable suffix protection')

// Node's streaming request omits Content-Length. Exercise the bounded fallback
// and cancellation while a chunk is still arriving.
function streaming(session,index=0){
 const req=request(base+'/chunk',{method:'POST',headers:{'X-Transfer':session,'X-Index':String(index)}})
 req.setTimeout(8000,()=>req.destroy(Error('chunk timeout')))
 return req
}
const empty=await post('/offer',{name:stamp+'-empty.txt',size:0})
await chunk(empty.session,0,Buffer.alloc(0))
assert.equal((await readFile(join(dest,stamp+'-empty.txt'))).length,0)
for(const length of [12,16]){
 const wrong=await post('/offer',{name:stamp+'-bad.bin',size:15})
 await chunk(wrong.session,0,Buffer.alloc(length),400)
}
const streamName=stamp+'-stream.bin'
const stream=await post('/offer',{name:streamName,size:2097152})
const piece=data.subarray(0,2097152)
await chunk(stream.session,1,piece,409)
await chunk(stream.session,0,piece,403,true)
const body=seal(piece,'chunk/'+stream.session+'/0')
const req=streaming(stream.session)
const reply=once(req,'response')
req.write(body.subarray(0,23))
req.end(body.subarray(23))
const [res]=await reply
assert.equal(res.statusCode,200)
res.resume()
assert.deepEqual(await readFile(join(dest,streamName)),piece)
const slow=await post('/offer',{name:stamp+'-slow.bin',size:2097152})
const held=streaming(slow.session)
held.on('error',()=>{}) // The receiver may abort this socket when cancelled.
held.write(body.subarray(0,100))
await new Promise(r=>setTimeout(r,100))
try{
 await post('/cancel',slow)
 for(let i=0;i<100 && (await readdir(dest)).some(n=>n.endsWith('.partial'));i++)
   await new Promise(r=>setTimeout(r,20))
 assert(!(await readdir(dest)).some(n=>n.endsWith('.partial')||n===stamp+'-slow.bin'||n===stamp+'-bad.bin'))
}finally{held.destroy()}
const again=await post('/offer',{name:stamp+'-again.bin',size:1})
await chunk(again.session,0,Buffer.of(42))
assert.deepEqual(await readFile(join(dest,stamp+'-again.bin')),Buffer.of(42))
console.log('PASS empty file, size checks, out-of-order, tamper retry, chunked HTTP, slow cancellation and recovery')


// A single approval binds all names and sizes. The second slot may arrive
// early, but must never be written to the preceding file.
const manifest=[
 {name:stamp+'-keep.HEIC',size:piece.length},
 {name:stamp+'-stop.mov',size:piece.length+1}
]
await post('/offer',{files:[]},413)
await post('/offer',{files:[manifest[0],{name:'bad',size:-1}]},413)
await post('/offer',{files:Array(1001).fill(manifest[0])},413)
const batch=await post('/offer',{files:manifest})
assert.equal(batch.window,2)
await chunk(batch.session,2,piece,409)
await chunk(batch.session,0,piece)
await chunk(batch.session,0,piece,409)
await chunk(batch.session,1,piece)
await post('/cancel',batch)
for(let i=0;i<100 && (await readdir(dest)).some(n=>n.endsWith('.partial'));i++)
 await new Promise(r=>setTimeout(r,20))
assert.deepEqual(await readFile(join(dest,manifest[0].name)),piece)
assert(!(await readdir(dest)).some(n=>n.endsWith('.partial')||n===manifest[1].name))
const dup=stamp+'-copy.mp4'
const zeros=await post('/offer',{files:[{name:dup,size:0},{name:dup,size:1}]})
async function sendEntry(index,bytes){
 const body=seal(bytes,'chunk/'+zeros.session+'/'+index)
 const reply=await fetch(base+'/chunk',{method:'POST',headers:{'X-Transfer':zeros.session,'X-Index':String(index)},body})
 assert.equal(reply.status,200)
 const data=unseal(Buffer.from(await reply.arrayBuffer()),'ok/'+zeros.session+'/'+index)
 assert.deepEqual(data,{done:index,completed:index+1})
}
const early=sendEntry(1,Buffer.of(123))
await new Promise(r=>setTimeout(r,50))
await Promise.all([early,sendEntry(0,Buffer.alloc(0))])
assert.equal((await readFile(join(dest,dup))).length,0)
assert.deepEqual(await readFile(join(dest,dup.replace('.mp4',' (1).mp4'))),Buffer.of(123))
await chunk(zeros.session,2,Buffer.of(1),410)
console.log('PASS approved batch scope, cancel preserves complete files, duplicate names, empty and out-of-order files')
