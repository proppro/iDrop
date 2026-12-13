// Impose the same 400 ms acknowledgement latency on both builds; no bandwidth cap.
const {chromium}=require('playwright-core')
const {readFile}=require('node:fs/promises')
const {join}=require('node:path')
const {randomBytes}=require('node:crypto')
const assert=require('node:assert/strict')
async function run(){
 const qa=process.argv[2]
 const link=(await readFile(join(qa,'remote-test-link'),'utf8')).trim()
 assert(link.startsWith('http://127.0.0.1:49186/send#'))
 const browser=await chromium.launch({channel:'msedge'})
 try{
  const page=await browser.newPage()
  await page.addInitScript(()=>{
   Object.defineProperty(window,'RTCPeerConnection',{value:undefined})
   const raw=WebSocket.prototype.send,seen=new Set()
   window.stats={chunks:0,connections:0,first:0}
   WebSocket.prototype.send=function(v){
    if(!seen.has(this)){
     const handler=this.onmessage
     this.onmessage=function(e){setTimeout(()=>handler.call(this,e),400)}
     seen.add(this)
    }else{
     if(!stats.first)stats.first=performance.now()
     stats.chunks++
     stats.connections=seen.size
    }
    raw.call(this,v)
   }
  })
  await page.goto(link)
  await page.waitForFunction(()=>document.querySelector('#connection').textContent.includes('流式'))
  const file={name:'delay-'+Date.now()+'.bin',mimeType:'application/octet-stream',buffer:randomBytes(8*1024*1024)}
  await page.locator('#picker').setInputFiles(file)
  await page.locator('#files').waitFor()
  const elapsed=await page.evaluate(()=>({...stats,ms:Math.round(performance.now()-stats.first),status:document.querySelector('#status').textContent}))
  console.log(elapsed)
  assert.equal(elapsed.status,'已送达')
  assert.equal(elapsed.chunks,128)
  assert(file.buffer.equals(await readFile(join(qa,'Received',file.name))))
 }finally{await browser.close()}
}
run().catch(e=>{console.error(e.name,e.stack.split('\n').find(l=>l.includes('verify-delay.cjs')));process.exitCode=1})
