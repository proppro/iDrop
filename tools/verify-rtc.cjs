// Isolated browser and Debug receiver on loopback. Never use real pairing data.
const {chromium}=require('playwright-core')
const {readFile}=require('node:fs/promises')
const {join}=require('node:path')
const assert=require('node:assert/strict')
const {randomBytes,createHash}=require('node:crypto')
const hash=data=>createHash('sha256').update(data).digest('hex')
async function test(){
 const qa=process.argv[2]
 const link=(await readFile(join(qa,'remote-test-link'),'utf8')).trim()
 const home='http://127.0.0.1:49186'
 assert(link.startsWith(home+'/send#'))
 const post=(path,opts={})=>fetch(home+path,{method:'POST',body:randomBytes(80),...opts})
 assert.equal((await post('/s/unknown')).status,404)
 assert.equal((await post('/hello',{headers:{Origin:'https://unrelated.invalid'}})).status,403)
 assert.equal((await post('/signal')).status,403)
 assert.equal((await post('/offer')).status,403)
 assert.equal((await fetch(home+'/')).status,404)
 console.log('PASS separate origin, invalid key, shortcut blocked')
 const browser=await chromium.launch({channel:'msedge'})
 try{
  const page=await browser.newPage({viewport:{width:390,height:780},isMobile:true,hasTouch:true})
  page.setDefaultTimeout(30000)
  const errors=[]
  page.on('pageerror',e=>errors.push(e.name))
  page.on('response',r=>{const path=new URL(r.url()).pathname;if(['/signal','/probe','/hello'].includes(path))console.log(path,r.status())})
  await page.addInitScript(()=>{
    const original=window.fetch
    window.sent=[]
    window.fetch=async function(path,opts){
      const u=new URL(path,location.href)
      if(u.pathname==='/probe' && window.mode==='peer')await new Promise(r=>setTimeout(r,500))
      if(['/offer','/chunk'].includes(u.pathname)){
        window.sent.push(u.pathname)
        if(window.mode==='peer')throw new Error('HTTPS file route disabled')
      }
      return original.call(this,path,opts)
    }
    if(sessionStorage.noRtc)Object.defineProperty(window,'RTCPeerConnection',{value:undefined})
    Object.defineProperty(window,'WebSocket',{value:undefined})
  })
  await page.goto(link)
  for(const mode of ['peer','relay']){
    if(mode==='relay'){
      await page.evaluate(()=>sessionStorage.noRtc='1')
      await page.reload()
    }
    await page.locator('#connection.on').waitFor()
    assert.equal(await page.evaluate(()=>location.hash),'')
    assert.equal(await page.locator('#endpoint').inputValue(),'')
    if(mode==='peer')await page.waitForFunction(()=>document.querySelector('#connection').textContent==='点对点直连')
    await page.evaluate(v=>window.mode=v,mode)
    const files=[0,8432177,328617].map((size,i)=>({name:mode+Date.now()+i+'.bin',mimeType:'application/octet-stream',buffer:randomBytes(size)}))
    await page.locator('#picker').setInputFiles(files)
    await page.locator('#files').waitFor({state:'visible'})
    const route=await page.locator('#connection').textContent()
    console.log(mode,route,await page.locator('#status').textContent())
    assert.equal(route,mode==='peer'?'点对点直连':'加密中转')
    assert.equal(await page.locator('#status').textContent(),'已送达 3 个文件')
    assert.equal((await page.evaluate(()=>window.sent)).length,mode==='peer'?0:1+files.reduce((n,f)=>n+Math.max(1,Math.ceil(f.buffer.length/131072)),0))
    for(const file of files)assert.equal(hash(await readFile(join(qa,'Received',file.name))),hash(file.buffer))
    console.log('PASS',mode,'empty, multi-block, multi-file SHA-256')
    if(mode==='peer'&&process.env.IDROP_LARGE==='1'){
      const name='large'+Date.now()+'.bin'
      await page.evaluate(name=>{
        const chunks=Array.from({length:300},(_,n)=>new Uint8Array(1048576).fill(n))
        send([new File(chunks,name)])
      },name)
      await page.locator('#files').waitFor({state:'visible',timeout:180000})
      assert.equal(await page.locator('#status').textContent(),'已送达')
      const expected=createHash('sha256')
      for(let i=0;i<300;i++)expected.update(Buffer.alloc(1048576,i))
      assert.equal(hash(await readFile(join(qa,'Received',name))),expected.digest('hex'))
      console.log('PASS 300 MiB peer SHA-256')
    }
  }
  assert.deepEqual(errors,[])
 }finally{await browser.close()}
}
test().catch(e=>{console.error(e.stack.split('\n').filter(l=>l.includes('verify-rtc.cjs')).at(-1),e.message.split('\n')[0].split('#')[0]);process.exitCode=1})
