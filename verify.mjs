import {readFile,readdir} from "node:fs/promises"
import {join} from 'node:path'
import assert from 'node:assert/strict'
import {randomBytes} from 'node:crypto'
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
 if(!r.ok||path=='/cancel')return
 return unseal(Buffer.from(await r.arrayBuffer()),'reply/'+body.subarray(0,12).toString('hex').toUpperCase())
}
const page=await (await fetch(url)).text()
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

