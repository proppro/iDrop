// Requires playwright-core and Edge. Only use with iDrop's loopback QA build.
const {chromium}=require('playwright-core')
const {createHash}=require('node:crypto')
const {createReadStream}=require('node:fs')
const {readFile,writeFile,mkdtemp,unlink,rmdir}=require('node:fs/promises')
const {join}=require('node:path')
const assert=require('node:assert/strict')

async function hash(file){
  const sha=createHash('sha256')
  for await(const bytes of createReadStream(file))sha.update(bytes)
  return sha.digest('hex')
}

async function main(){
  const [qa,mode='lan',size='64',runs='3']=process.argv.slice(2)
  assert(['lan','native','fallback'].includes(mode))
  assert(Number.isInteger(+size) && +size>=1 && +size<=4096)
  assert(Number.isInteger(+runs) && +runs>=1 && +runs<=10)
  const link=await readFile(join(qa,'local-test-link'),'utf8')
  assert(link.startsWith('http://127.0.0.1:49183/#'))
  const dir=await mkdtemp(join(qa,'browser-'))
  const name=dir.split(/[\/\\]/).pop()+'.bin'
  const input=join(dir,name),output=join(qa,'Received',name)
  const data=Buffer.alloc(1024*1024)
  for(let i=0;i<data.length;i+=32)createHash('sha256').update(String(i)).digest().copy(data,i)
  for(let i=0;i<Number(size);i++){
    data.writeUInt32LE(i)
    await writeFile(input,data,{flag:'a'})
  }
  const expected=await hash(input)
  const browser=await chromium.launch({channel:'msedge'})
  try{
    const page=await browser.newPage({viewport:{width:390,height:780},isMobile:true,hasTouch:true})
    const errors=[]
    page.on('pageerror',e=>errors.push(e.name))
    await page.addInitScript(({mode,delay})=>{
      // A loopback origin normally exposes subtle even when a LAN HTTP page cannot.
      if(mode!=='native')Object.defineProperty(crypto,'subtle',{value:undefined})
      if(mode==='fallback')Object.defineProperty(window,'Worker',{value:undefined})
      let prepared=0,failed=0
      if(window.Worker)window.Worker=class extends Worker {
        constructor(...args){
          super(...args)
          this.addEventListener('message',e=>e.data ? prepared++ : failed++)
          this.addEventListener('error',()=>failed++)
        }
      }
      const original=window.fetch
      window.fetch=async function(route,init){
        const begin=performance.now()
        const response=await original.call(this,route,init)
        if(route==='/offer'){prepared=failed=0;window.stats={start:performance.now(),upload:0,blocks:0}}
        if(route==='/chunk'){
          if(delay)await new Promise(r=>setTimeout(r,delay))
          stats.upload+=performance.now()-begin
          stats.blocks++
          stats.prepared=prepared
          stats.failed=failed
          if(window.cancelAfterFirst && stats.blocks===1)document.querySelector('#cancel').click()
        }
        return response
      }
    },{mode,delay:Number(process.env.IDROP_ACK_MS||0)})
    await page.goto(link)
    await page.locator('#connection.on').waitFor({timeout:8000})
    const networkBytes=()=>page.evaluate(()=>{
      const nav=performance.getEntriesByType('navigation')[0]
      return {body:nav.encodedBodySize,transfer:nav.transferSize}
    })
    const first=await networkBytes()
    await page.reload()
    await page.locator('#connection.on').waitFor({timeout:8000})
    console.log(JSON.stringify({mode,first,repeat:await networkBytes(),sizeMiB:Number(size),expected}))
    for(let i=0;i<=Number(runs);i++){
      await page.evaluate(async()=>{
        window.finish=new Promise(resolve=>{
          const status=document.querySelector('#status')
          const observer=new MutationObserver(()=>{
            if(status.textContent==='已送达'){
              observer.disconnect()
              resolve({...stats,ms:performance.now()-stats.start})
            }
          })
          observer.observe(status,{childList:true})
        })
      })
      await page.locator('#picker').setInputFiles(input)
      await page.locator('#files').waitFor({state:'visible',timeout:Math.max(60000,Number(size)*1000)})
      assert.equal(await page.locator('#status').textContent(),'已送达')
      const result=await page.evaluate(()=>window.finish)
      assert(result.blocks>=Math.ceil(Number(size)/2))
      assert.equal(await hash(output),expected)
      await unlink(output)
      console.log(JSON.stringify({run:i,ms:Math.round(result.ms),fetchMs:Math.round(result.upload),workers:result.prepared,failed:result.failed,
        MiBps:+(Number(size)*1000/result.ms).toFixed(2)}))
    }
    if(+size>2 && mode==='lan'){
      await page.evaluate(()=>window.cancelAfterFirst=true)
      await page.locator('#picker').setInputFiles(input)
      await page.getByText('已取消',{exact:true}).waitFor({timeout:10000})
      await page.waitForTimeout(500)
      const {readdir}=require('node:fs/promises')
      assert(!(await readdir(join(qa,'Received'))).some(n=>n===name || n.endsWith('.partial')))
      await page.evaluate(()=>window.cancelAfterFirst=false)
      const retry=Buffer.from('iDrop retry')
      await page.locator('#picker').setInputFiles({name,mimeType:'application/octet-stream',buffer:retry})
      await page.getByText('已送达',{exact:true}).waitFor({timeout:10000})
      assert.deepEqual(await readFile(output),retry)
      await unlink(output)
    }
    assert.deepEqual(errors,[])
  }finally{
    await browser.close()
    await unlink(input)
    await rmdir(dir)
  }
}
main().catch(e=>{console.error(e.message.split('\n')[0].split('#')[0]);process.exitCode=1})
