// All candidates come from the paired computer. No file or pairing key is
// sent during discovery. Use a fresh, authenticated reply before switching.
function createRoutes(transfer, validHost, expectedCode, onRoute) {
  const storage='idrop.routes'
  let active=location.host, info, lastCheck=0
  function remember(hello) {
    info=hello
    try {
      localStorage.setItem(storage,JSON.stringify({
        code:hello.code,lan:hello.lan,direct:hello.direct,stable:hello.stable
      }))
    } catch {}
  }
  function urls(saved) {
    return [...new Set([saved?.direct,saved?.lan,saved?.stable].filter(validHost))]
  }
  const url=host=>host===location.host?'':'http://'+host
  function select(host,local) {
    active=host
    transfer.select(url(host))
    onRoute(!!info.direct && local===info.direct)
  }
  async function timed(host,path,fields,limit,signal) {
    const cancel=new AbortController(), stop=()=>cancel.abort()
    if(signal?.aborted)stop()
    signal?.addEventListener('abort',stop,{once:true})
    const timer=setTimeout(stop,limit)
    try {
      const data=await transfer.post(path,fields,cancel.signal,url(host))
      if(!/^[A-F0-9]{6}$/.test(data.code) || (expectedCode && data.code!==expectedCode)
          || (info && data.code!==info.code))throw Error('配对信息已变化，请重新扫码')
      return data
    } finally {
      clearTimeout(timer)
      signal?.removeEventListener('abort',stop)
    }
  }
  async function connect(quiet=false,signal) {
    let saved=info
    if(!saved)try{saved=JSON.parse(localStorage.getItem(storage))}catch{}
    const primary=active
    let host=primary, hello
    try {
      hello=await timed(host,'/hello',quiet?{quiet:true}:{},saved?1200:4500,signal)
    } catch(error) {
      if(signal?.aborted)throw error
      const others=urls(saved).filter(h=>h!==primary)
      if(!others.length)throw error
      try{
        const first=await Promise.any(others.map(async h=>({
          host:h,hello:await timed(h,'/hello',{quiet:true},1500,signal)
        })))
        host=first.host
        hello=first.hello
      }catch{throw error}
    }
    remember(hello)
    select(host,hello.here)
    lastCheck=0
    return hello
  }
  async function tryDirect(signal) {
    if(!info?.direct)return false
    const host=info.direct
    try{
      const r=await timed(host,'/hello',{quiet:true},1100,signal)
      if(r.direct!==host || r.here!==host)return false
      remember(r)
      select(host,host)
      lastCheck=Date.now()
      return true
    }catch{return false}
  }
  async function choose(total,signal) {
    if(!info)return
    const large=total>=8*1024*1024
    if(!large && !info.direct && !info.smart)return
    if(lastCheck && large && Date.now()-lastCheck<20000){
      const measured=lastCheck
      const oldDirect=info.direct
      await connect(true,signal)
      if(info.direct===oldDirect){lastCheck=measured;return}
    }
    // The hotspot may have appeared since the page was opened.
    if(info.direct || info.smart)await connect(true,signal)
    if(!large || !info.direct || !info.lan || info.lan===info.direct)return
    const candidates=[info.direct,info.lan].filter(validHost)
    if(candidates.length!==2)return
    const payload={pad:'0'.repeat(128*1024)}
    async function sample(host){
      try {
        const start=performance.now()
        const r=await timed(host,'/probe',payload,950,signal)
        return r.bytes===payload.pad.length+10?performance.now()-start:Infinity
      }catch{return Infinity}
    }
    const [direct,lan]=await Promise.all(candidates.map(sample))
    if(signal.aborted)return
    if(isFinite(direct) || isFinite(lan)){
      // Prefer direct routing when timings differ only by a few milliseconds.
      const best=direct<=lan*1.10+3?info.direct:info.lan
      select(best,best)
      lastCheck=Date.now()
      if(total>=64*1024*1024 && !isFinite(direct) && lan>20 && info.ssid)return info.ssid
    }
  }
  return {connect,choose,tryDirect}
}
