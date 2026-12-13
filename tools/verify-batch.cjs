// End-to-end browser test against the isolated --qa --auto instance only.
const {chromium}=require('playwright-core')
const {createHash}=require('node:crypto')
const {readFile,readdir}=require('node:fs/promises')
const {join}=require('node:path')
const assert=require('node:assert/strict')
const sha=bytes=>createHash('sha256').update(bytes).digest('hex')
async function main(){
  const qa=process.argv[2], folder=join(qa,'Received')
  const link=await readFile(join(qa,'local-test-link'),'utf8')
  assert(link.startsWith('http://127.0.0.1:49183/#'))
  const browser=await chromium.launch({channel:'msedge'})
  try{
    const page=await browser.newPage({viewport:{width:390,height:780},isMobile:true,hasTouch:true})
    const errors=[]
    page.on('pageerror',e=>errors.push(e.name))
    page.setDefaultTimeout(25000)
    await page.addInitScript(()=>{
      Object.defineProperty(crypto,'subtle',{value:undefined})
      const send=window.fetch
      window.offers=window.active=window.max=0
      window.fetch=async function(route,options){
        if(route==='/offer')window.offers++
        if(route!=='/chunk')return send(route,options)
        window.max=Math.max(window.max,++window.active)
        try{
          // Ensure the second block arrives before the first.
          if(options.headers['X-Index']==='0')await new Promise(r=>setTimeout(r,140))
          return await send(route,options)
        }finally{window.active--}
      }
      window.progress=[]
      document.addEventListener('DOMContentLoaded',()=>{
        const meter=document.querySelector('#meter')
        new MutationObserver(()=>window.progress.push(meter.value)).observe(meter,{attributes:true,attributeFilter:['value']})
      })
    })
    await page.goto(link)
    await page.locator('#connection.on').waitFor()
    const [jpeg,video]=await page.evaluate(async()=>{
      const canvas=document.createElement('canvas')
      canvas.width=360;canvas.height=240
      const ctx=canvas.getContext('2d')
      const gradient=ctx.createLinearGradient(0,0,360,240)
      gradient.addColorStop(0,'#49cdff');gradient.addColorStop(1,'#4a21cb')
      ctx.fillStyle=gradient;ctx.fillRect(0,0,360,240)
      const jpeg=canvas.toDataURL('image/jpeg',.93).split(',')[1]
      const stream=canvas.captureStream(15)
      const recorder=new MediaRecorder(stream,{mimeType:'video/webm'})
      const parts=[]
      recorder.ondataavailable=e=>parts.push(e.data)
      const done=new Promise(resolve=>recorder.onstop=resolve)
      recorder.start()
      for(let i=0;i<8;i++){
        ctx.fillStyle='white';ctx.fillRect(i*40,80,20,80)
        await new Promise(r=>setTimeout(r,80))
      }
      recorder.stop()
      await done
      stream.getTracks().forEach(t=>t.stop())
      return [jpeg,Array.from(new Uint8Array(await new Blob(parts).arrayBuffer()))]
    })
    const stamp=Date.now()
    const pic=Buffer.from(jpeg,'base64'), movie=Buffer.from(video)
    assert(pic.length>1000 && movie.length>100)
    const items=Array.from({length:100},(_,i)=>({
      name:stamp+'-'+i+(i<98?'.jpg':'.webm'),
      mimeType:i<98?'image/jpeg':'video/webm',
      buffer:i<98?pic:movie
    }))
    const log=async()=> (await readFile(join(qa,'batch-log.txt'),'utf8').catch(()=>'')).trim().split(/\s+/).filter(Boolean)
    const before=(await log()).length
    const start=Date.now()
    await page.locator('#picker').setInputFiles(items)
    await page.getByText('已送达 100 个文件',{exact:true}).waitFor()
    const elapsed=Date.now()-start
    const {offers,max,progress}=await page.evaluate(()=>({offers,max,progress}))
    assert.equal(offers,1)
    assert.equal(max,2)
    assert.deepEqual((await log()).slice(before),['100'])
    assert.equal(progress.at(-1),100)
    assert(progress.every((n,i)=>!i||n>=progress[i-1]))
    for(const item of items)assert.equal(sha(await readFile(join(folder,item.name))),sha(item.buffer))
    console.log('PASS 100 files, 1 Windows prompt, 2 in flight, ordered progress, JPEG and WebM SHA-256 match, '+elapsed+' ms including approval')
    const file=(name,buffer)=>({name:name+stamp+'.bin',mimeType:'application/octet-stream',buffer})
    await page.waitForTimeout(350)
    const rejected=[file('reject',pic),file('not-saved',movie)]
    await page.locator('#picker').setInputFiles(rejected)
    await page.getByText('电脑已拒绝',{exact:true}).waitFor()
    const names=await readdir(folder)
    assert(!rejected.some(item=>names.includes(item.name)))
    assert.deepEqual(errors,[])
    console.log('PASS whole batch rejected, no leftovers')
  }finally{await browser.close()}
}
main().catch(e=>{console.error(e.message.split('\n')[0].split('#')[0]);process.exitCode=1})
