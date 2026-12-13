// Used by both the page and its local encryption workers. Only the page sends data.
const createTransfer = (() => {
  const utf8 = new TextEncoder(), decoder = new TextDecoder()
  const block = 2 * 1024 * 1024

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

    async function request(path, {iv,encrypted}, context, signal, headers) {
      // Blob preserves the wire format without a second JS concatenation.
      const body = new Blob([iv,encrypted])
      const r = await fetch(path, {method:'POST',body,signal,headers,cache:'no-store'})
      if (!r.ok) throw Error((await r.text()).slice(0,90) || '连接失败')
      if (path === '/cancel') return
      const reply = new Uint8Array(await r.arrayBuffer())
      const cipher = gcm(key, reply.subarray(0,12), utf8.encode(context))
      return JSON.parse(decoder.decode(cipher.decrypt(reply.subarray(12))))
    }

    function post(path, fields, signal) {
      const body = seal(key, utf8.encode(JSON.stringify(fields)), path)
      const nonce = Array.from(body.iv, n => n.toString(16).padStart(2,'0')).join('').toUpperCase()
      return request(path,body,'reply/'+nonce,signal)
    }

    async function upload(file, ticket, signal, progress) {
      const count = Math.max(1, Math.ceil(file.size / block))
      const width = Math.min(count, Math.max(2, Math.min(4,(navigator.hardwareConcurrency || 4)-1)))
      const session = ticket.session
      // A slot holds at most one pending block. Drain in index order even if
      // different workers finish out of order, including the final short block.
      const queue = []
      function schedule(i) {
        if (i >= count || signal.aborted) return
        const slice = file.slice(i * block, (i+1) * block)
        queue.push(prepare(slice, 'chunk/'+session+'/'+i, i % width, signal)
          .catch(error => ({error})))
      }
      for (let i=0; i<width; i++) schedule(i)
      for (let i=0; i<count; i++) {
        const body = await queue.shift()
        if (signal.aborted) throw new DOMException('Cancelled','AbortError')
        if (body.error) throw body.error
        const ack = request('/chunk', body, 'ok/'+session+'/'+i, signal,
          {'X-Transfer':session,'X-Index':String(i)})
        schedule(i + width)
        const {done} = await ack
        if (done !== Math.min(file.size, (i+1)*block)) throw Error('接收进度不匹配，请重新发送')
        progress(file.size ? Math.round(100*done/file.size) : 100)
      }
    }

    function dispose() {
      for (const worker of workers) worker?.terminate()
      workers.length = 0
      if (source) URL.revokeObjectURL(source)
      source = null
    }
    return {post,upload,dispose}
  }
})()
