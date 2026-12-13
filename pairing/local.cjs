const {Miniflare,convertV4MiniflareOptions}=require('miniflare')
const build=require('./build.cjs')
module.exports=async function local(port=49187){
 const options={host:'127.0.0.1',port,cf:false,logRequests:false,modules:true,
  compatibilityDate:'2025-09-01',script:build(),
  durableObjects:{ROOMS:{className:'Room',useSQLite:true}}}
 const instance=new Miniflare(convertV4MiniflareOptions(options))
 try{await instance.ready;return instance}
 catch(e){await instance.dispose();throw e}
}
if(require.main===module)module.exports().then(()=>console.log('Pairing test service ready on loopback')).catch(e=>{console.error(e);process.exitCode=1})
