const {chromium}=require('playwright-core')
const {readFile}=require('node:fs/promises')
const {join}=require('node:path')
const {randomBytes}=require('node:crypto')
const assert=require('node:assert/strict')
async function run(){
 const qa=process.argv[2],old=process.argv[3]==='baseline'
 const link=(await readFile(join(qa,'remote-test-link'),'utf8')).trim()
 assert(link.startsWith('http://127.0.0.1:49186/send#'))
 const browser=await chromium.launch({channel:'msedge'})
 try{
  const page=await browser.newPage()
  await page.addInitScript(()=>{
   let raw=window.fetch
   const nativeSend=WebSocket.prototype.send
   window.wsFrames=window.posts=0
   WebSocket.prototype.send=function(packet){window.wsFrames++;return nativeSend.call(this,packet)}
   window.fetch=async function(path,options){
    if(path==='/chunk')window.posts++
    if(path==='/signal')await new Promise(r=>setTimeout(r,14000))
    if(path==='/probe')await new Promise(r=>setTimeout(r,1100))
    if(path==='/offer')window.delay=performance.now()-window.clicked
    return raw.call(this,path,options)
   }
   window.steps=[]
   document.addEventListener('DOMContentLoaded',()=>{
    const meter=document.querySelector('#meter')
    document.querySelector('#picker').addEventListener('change',()=>window.clicked=performance.now(),true)
    new MutationObserver(()=>steps.push(meter.value)).observe(meter,{attributes:true,attributeFilter:['value']})
   })
  })
  await page.goto(link)
  await page.locator('#connection.on').waitFor()
  await page.waitForTimeout(220)
  const file={name:'slow-'+Date.now()+'.bin',mimeType:'application/octet-stream',buffer:randomBytes(9*1024*1024)}
  await page.locator('#picker').setInputFiles(file)
  await page.locator('#files').waitFor()
  const result=await page.evaluate(()=>({wsFrames,posts,delay:Math.round(window.delay),steps:steps.length,route:document.querySelector('#connection').textContent,status:document.querySelector('#status').textContent}))
  console.log(result)
  assert.equal(result.status,'已送达')
  assert(file.buffer.equals(await readFile(join(qa,'Received',file.name))))
  if(!old){assert(result.delay<600);assert(result.wsFrames>64);assert.equal(result.posts,0);assert(result.steps>64)}
 }finally{await browser.close()}
}
run().catch(e=>{console.error(e.name,e.stack.split('\n').find(l=>l.includes('verify-slow.cjs')));process.exitCode=1})
