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
    let base=""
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
      const r = await fetch(origin+path, {method:'POST',body,signal,headers,cache:'no-store',redirect:'error',credentials:'omit'})
      if (!r.ok) throw Error((await r.text()).slice(0,90) || '连接失败')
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

    async function upload(files, {session,block,window}, signal, progress) {
      if(block!==2097152 || window!==2) throw Error('请刷新网页后重试')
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
      async function confirm() {
        const {task,ack}=pending.shift()
        const reply=await ack
        if(signal.aborted)throw new DOMException('Cancelled','AbortError')
        if(reply.error)throw reply.error
        if(reply.done!==task.done || reply.completed!==task.completed)
          throw Error('接收进度不匹配，请重新发送')
        progress(reply)
      }
      for(let i=0;i<width;i++)schedule()
      while(queue.length) {
        if(pending.length===window)await confirm()
        const {task,ready}=queue.shift()
        const body=await ready
        if(signal.aborted)throw new DOMException('Cancelled','AbortError')
        if(body.error)throw body.error
        const ack=safe(request('/chunk',body,'ok/'+session+'/'+task.index,signal,
          {'X-Transfer':session,'X-Index':String(task.index)}))
        pending.push({task,ack})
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
    return {post,upload,dispose,select:origin=>{base=origin}}
  }
})()
