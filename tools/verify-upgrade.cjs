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
   const raw=window.fetch,emit=RTCDataChannel.prototype.send
   window.metrics={ws:0,peer:0,offers:0,steps:[]}
   RTCDataChannel.prototype.send=function(v){
     if(typeof v==='string' && JSON.parse(v).path==='/chunk')metrics.peer++
     return emit.call(this,v)
   }
   window.fetch=async function(path,options){
    if(path==='/signal')while(!metrics.ws)await new Promise(r=>setTimeout(r,10))
    if(path==='/offer')metrics.offers++
    return raw.call(this,path,options)
   }
   const sock=WebSocket.prototype.send
   let at=0
   WebSocket.prototype.send=function(v){
    if(v.size>8000)metrics.ws++
    at=Math.max(at,Date.now())+25
    setTimeout(()=>sock.call(this,v),at-Date.now())
   }
   document.addEventListener('DOMContentLoaded',()=>{
    const meter=document.querySelector('#meter')
    new MutationObserver(()=>metrics.steps.push(meter.value)).observe(meter,{attributes:true,attributeFilter:['value']})
   })
  })
  await page.goto(link)
  await page.waitForFunction(()=>document.querySelector('#connection').textContent.includes('流式'))
  const file={name:'upgrade-'+Date.now()+'.bin',mimeType:'application/octet-stream',buffer:randomBytes(12*1024*1024)}
  await page.locator('#picker').setInputFiles(file)
  await page.locator('#files').waitFor()
  const data=await page.evaluate(()=>({...metrics,status:document.querySelector('#status').textContent}))
  console.log('Stream chunks',data.ws,'peer chunks',data.peer,'offers',data.offers,data.status)
  assert(data.ws>0&&data.peer>0&&data.ws+data.peer===192)
  assert.equal(data.offers,1)
  assert.equal(data.status,'已送达')
  assert(data.steps.every((v,i)=>!i||v>=data.steps[i-1]))
  assert(file.buffer.equals(await readFile(join(qa,'Received',file.name))))
  console.log('PASS mid-transfer upgrade, monotonic progress, exact file bytes')
 }finally{await browser.close()}
}
run().catch(e=>{console.error(e.name,e.stack.split('\n').find(l=>l.includes('verify-upgrade.cjs')));process.exitCode=1})
