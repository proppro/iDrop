const fs=require('node:fs'),path=require('node:path')
const read=file=>fs.readFileSync(path.join(__dirname,'..',file),'utf8')
function build(){
 let page=read('phone.html')
 for(const [marker,name] of Object.entries({CIPHER:'cipher',TRANSFER:'transfer',RTC:'rtc',PAIR:'pair',ROUTES:'routes',QR_READER:'qr-reader'})){
  page=page.replace('/*'+marker+'*/',()=>read(name+'.js'))
 }
 return 'const PHONE_HTML='+JSON.stringify(page)+';\n'+read('pairing/worker.mjs')
}
module.exports=build
if(require.main===module){
 const dest=path.join(__dirname,'dist')
 fs.mkdirSync(dest,{recursive:true})
 fs.writeFileSync(path.join(dest,'worker.mjs'),build())
}
