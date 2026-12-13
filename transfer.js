// Used by both the page and its local encryption workers. Only the page sends data.
const createTransfer = (() => {
  const utf8 = new TextEncoder(), decoder = new TextDecoder()

  function seal(key, bytes, context) {
    const iv = crypto.getRandomValues(new Uint8Array(12))
    const encrypted = gcm(key, iv, utf8.encode(context)).encrypt(bytes)
    return {iv, encrypted}
  }

  if (typeof document === 'undefined') {
    self.onmessage = async ({data: {key, slice, context}}) => {
      try {
        const result = seal(key, new Uint8Array(await slice.arrayBuffer()), context)
        self.postMessage(result, [result.encrypted.buffer])
      } catch { self.postMessage(null) }
    }
    return
  }

  // Copy only the two static scripts. The pairing secret never appears in a URL.
  const workerSource = document.currentScript.textContent
  return function createTransfer(key) {
    const native = crypto.subtle?.importKey('raw', key, 'AES-GCM', false, ['encrypt']).catch(() => null)
    let base="", delivered, recovery=''
    let source
    const workers = []

    async function prepare(slice, context, slot, signal) {
      const aes = await native
      if (signal.aborted) throw new DOMException('Cancelled','AbortError')
      if (!aes && typeof Worker !== 'undefined' && slice.size >= 262144 && workers[slot] !== null) {
        try {
          source ??= URL.createObjectURL(new Blob(['var window=self;\n', workerSource], {type:'text/javascript'}))
          const worker = workers[slot] ??= new Worker(source)
          const result = await new Promise(resolve => {
            const cancel = () => finish(null)
            function finish(value) {
              signal.removeEventListener('abort', cancel)
              resolve(value)
            }
            worker.onmessage = e => finish(e.data)
            worker.onerror = e => { e.preventDefault(); finish(null) }
            worker.onmessageerror = cancel
            signal.addEventListener('abort', cancel, {once:true})
            try { worker.postMessage({key, slice, context}) } catch { cancel() }
          })
          if (result) return result
        } catch { /* Workers can be disabled by the browser. */ }
        workers[slot]?.terminate()
        workers[slot] = null
      }
      if (signal.aborted) throw new DOMException('Cancelled','AbortError')
      const data = new Uint8Array(await slice.arrayBuffer())
      if (!aes) return seal(key, data, context)
      const iv = crypto.getRandomValues(new Uint8Array(12))
      const encrypted = await crypto.subtle.encrypt({name:'AES-GCM',iv,additionalData:utf8.encode(context)},aes,data)
      return {iv, encrypted}
    }

    async function request(path, {iv,encrypted}, context, signal, headers, origin=base) {
      // Blob preserves the wire format without a second JS concatenation.
      const body = new Blob([iv,encrypted])
      const options={method:'POST',body,signal,headers,cache:'no-store',redirect:'error',credentials:'omit'}
      const r=typeof origin==='function'?await origin(path,options):await fetch(origin+path,options)
      if (!r.ok) {
        const error=Error((await r.text()).slice(0,90) || '连接失败')
        error.status=r.status
        throw error
      }
      if (path === '/cancel') return
      const reply = new Uint8Array(await r.arrayBuffer())
      const cipher = gcm(key, reply.subarray(0,12), utf8.encode(context))
      return JSON.parse(decoder.decode(cipher.decrypt(reply.subarray(12))))
    }

    function post(path, fields, signal, origin=base) {
      const body = seal(key, utf8.encode(JSON.stringify(fields)), path)
      const nonce = Array.from(body.iv, n => n.toString(16).padStart(2,'0')).join('').toUpperCase()
      return request(path,body,'reply/'+nonce,signal,undefined,origin)
    }

    // Each entry (even an empty file) consumes a unique authenticated index.
    function* blocks(files, block) {
      let done=0, index=0, completed=0
      for(const file of files) {
        for(let offset=0;offset===0 || offset<file.size;offset+=block) {
          const slice=file.slice(offset,offset+block)
          done+=slice.size
          if(offset+slice.size===file.size)completed++
          yield {slice,index:index++,done,completed}
        }
      }
    }

    async function upload(files, {session,block,window,proof}, signal, progress) {
      if(!(block===2097152 && window===2 || block===65536 && (window===8 || window===32) || block===131072 && window===4 || block===262144 && window===12)) throw Error('请刷新网页后重试')
      const width=native?2:Math.max(2,Math.min(6,(navigator.hardwareConcurrency||4)-1))
      const source=blocks(files,block)
      const queue=[], pending=[]
      const safe=promise=>promise.catch(error=>({error}))
      function schedule() {
        if(signal.aborted)return
        const task=source.next().value
        if(!task)return
        const {slice,index}=task
        const context='chunk/'+session+'/'+index
        queue.push({task,ready:safe(prepare(slice,context,index%width,signal))})
      }
      const total=files.reduce((sum,file)=>sum+file.size,0)
      let drainBeforeResume=false
      const paired=typeof recovery==='function' && block===65536
      let confirmed=0,buffer=paired?2:window===32?8:window,started=performance.now()
      // A receipt is an authenticated, ordered prefix. It must match one of
      // the exact file boundaries queued by this sender, including empty files.
      async function bounded(action,ms){
        const controller=new AbortController(), abort=()=>controller.abort()
        if(signal.aborted)abort()
        signal.addEventListener('abort',abort,{once:true})
        const timer=setTimeout(abort,ms)
        try{return await action(controller.signal)}
        finally{clearTimeout(timer);signal.removeEventListener('abort',abort)}
      }
      async function repair(entry,reason){
        const {task}=entry
        // A replacement peer must fill all gaps before new data can take
        // the receiver's HTTP connection slots ahead of missing chunks.
        if(recovery)drainBeforeResume=true
        if(paired)buffer=2
        for(let attempt=0;attempt<4 && !signal.aborted;attempt++){
          if(attempt)await new Promise(resolve=>setTimeout(resolve,350*attempt))
          if(signal.aborted)break
          let state
          try{
            state=await bounded(s=>post('/receipt',{proof},s,recovery),paired?(attempt?12000:3500):5500)
          }catch(error){
            if(error.status===410||error.status===403)throw error
            continue
          }
          if(!Number.isInteger(state.next)||state.next<task.index)break
          if(state.next>task.index){
            const last=state.next===task.index+1?task:pending.find(p=>p.task.index===state.next-1)?.task
            if(!last||last.done!==state.done||last.completed!==state.completed||
                state.saved!==(last.completed===files.length))throw Error('电脑确认的文件进度不一致')
            confirmed=state.next
            return task
          }
          if(state.saved)break
          // Only resend a missing block. Same session, index and ciphertext;
          // the receiver rejects duplicates even if the first copy arrives late.
          try{return await bounded(s=>entry.retry(s),7500)}
          catch(error){reason=error}
        }
        if(signal.aborted)throw new DOMException('Cancelled','AbortError')
        if(reason?.status===410)throw reason
        throw Error('暂时无法确认接收结果，请先检查电脑上的文件')
      }
      async function confirm() {
        const entry=pending.shift(),{task,ack}=entry
        let reply
        if(!proof)reply=await ack
        else if(task.index<confirmed)reply=task
        else{
          let timer
          const wait=task.completed===files.length?3400:paired&&task.index===0?3500:6500
          try{
            reply=await Promise.race([ack,new Promise(resolve=>{
              timer=setTimeout(()=>resolve({error:Error('未收到回执')}),wait)
            })])
          }finally{clearTimeout(timer)}
          if(reply.error && !signal.aborted)reply=await repair(entry,reply.error)
        }
        if(signal.aborted)throw new DOMException('Cancelled','AbortError')
        if(reply.error)throw reply.error
        if(reply.done!==task.done || reply.completed!==task.completed)
          throw Error('接收进度不匹配，请重新发送')
        delivered?.(task.index,reply.done)
        // Keep the initial window on slow links. Do not queue megabytes of
        // relay traffic ahead of a late direct connection or a retry.
        if(paired && !drainBeforeResume && buffer<window){
          // Start with 128 KiB. Grow only as the receiver confirms real bytes.
          const rate=reply.done/Math.max(1,performance.now()-started)
          const target=rate<100?2:rate<400?4:rate<1000?8:rate<2500?16:window
          buffer=Math.min(buffer+1,Math.max(buffer,target))
        }else if(!paired && buffer<window && task.index>=7 && total>1048576 &&
            reply.done>512*(performance.now()-started))
          buffer=Math.min(window,buffer+1)
        progress({done:reply.done,completed:reply.completed})
      }
      for(let i=0;i<width;i++)schedule()
      while(queue.length) {
        if(pending.length>=buffer)await confirm()
        if(drainBeforeResume){
          while(pending.length)await confirm()
          drainBeforeResume=false
        }
        const {task,ready}=queue.shift()
        const body=await ready
        if(signal.aborted)throw new DOMException('Cancelled','AbortError')
        if(body.error)throw body.error
        const headers={'X-Transfer':session,'X-Index':String(task.index)}
        const send=(s,origin)=>request('/chunk',body,'ok/'+session+'/'+task.index,s,headers,origin)
        pending.push({task,ack:safe(send(signal)),retry:s=>send(s,recovery)})
        schedule()
      }
      while(pending.length)await confirm()
      if(signal.aborted)throw new DOMException('Cancelled','AbortError')
    }

    function dispose() {
      for (const worker of workers) worker?.terminate()
      workers.length = 0
      if (source) URL.revokeObjectURL(source)
      source = null
    }
    return {post,upload,dispose,select:(origin,observe,repair='')=>{base=origin;delivered=observe;recovery=repair}}
  }
})()
