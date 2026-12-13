// Use the isolated debug receiver with --qa --auto --dual. Both addresses are loopback.
const {chromium}=require('playwright-core')
const {readFile}=require('node:fs/promises')
const {join}=require('node:path')
const assert=require('node:assert/strict')
const {randomBytes,createHash}=require('node:crypto')
const sha=data=>createHash('sha256').update(data).digest('hex')
async function test(){
 const qa=process.argv[2]
 const link=(await readFile(join(qa,'local-test-link'),'utf8')).replace('http://127.0.0.2:49183/','http://127.0.0.1:49183/')
 assert(link.startsWith('http://127.0.0.1:49183/#'))
 const home='http://127.0.0.1:49183', direct='http://127.0.0.2:49183'
 const browser=await chromium.launch({channel:'msedge'})
 try{
  const page=await browser.newPage({viewport:{width:390,height:780},isMobile:true,hasTouch:true})
  page.setDefaultTimeout(12000)
  const errors=[]
  page.on('pageerror',e=>errors.push(e.name))
  const bytes=randomBytes(8*1024*1024+51)
  await page.addInitScript(()=>{
    const original=window.fetch
    window.sent=[]
    window.fetch=async function(path,opts){
      const u=new URL(path,location.href), alt=u.hostname==='127.0.0.2'
      if(u.pathname==='/probe'){
        if(alt && window.slow==='offline')throw new TypeError('offline')
        if(alt && window.slow==='invalid')return new Response(new Uint8Array(60))
        if(alt===(window.slow==='direct'))await new Promise(r=>setTimeout(r,240))
      }
      if(window.slow==='moved' && !alt)throw new TypeError('offline')
      if(['/offer','/chunk'].includes(u.pathname))sent.push(u.origin)
      return original.call(this,path,opts)
    }
  })
  await page.goto(link)
  await page.locator('#connection.on').waitFor()
  assert.equal(await page.evaluate(()=>location.hash),'')
  for(const [mode,target] of [['lan',direct],['direct',home],['offline',home],['invalid',home],['moved',direct]]){
    await page.reload()
    await page.locator('#connection.on').waitFor()
    await page.evaluate(value=>window.slow=value,mode)
    const name=mode+Date.now()+'.bin'
    await page.locator('#picker').setInputFiles({name,mimeType:'application/octet-stream',buffer:bytes})
    await page.locator('#files').waitFor({state:'visible'})
    const status=await page.locator('#status').textContent(); if(status!=='已送达')throw Error(mode+' '+status)
    const sent=await page.evaluate(()=>window.sent)
    assert.equal(sent.length,6)
    assert(sent.every(v=>v===target),mode)
    assert.equal(sha(await readFile(join(qa,'Received',name))),sha(bytes))
    console.log('PASS',mode,'selection, all 5 chunks on one route, SHA-256')
  }
  const preflight=origin=>fetch(direct+'/chunk',{method:'OPTIONS',headers:{origin,'Access-Control-Request-Method':'POST'}})
  assert.equal((await preflight(home)).status,204)
  assert.equal((await preflight('http://unrelated.invalid')).status,403)
  assert.equal((await fetch(direct+'/s/other',{method:'POST',headers:{origin:home}})).status,403)
  assert.deepEqual(errors,[])
  console.log('PASS same-device origin bounds and no browser errors')
 }finally{await browser.close()}
}
test().catch(e=>{console.error(e.stack.split("\n").filter(l=>l.includes("verify-routes.cjs")).at(-1),e.message.split('\n')[0].split('#')[0]);process.exitCode=1})
