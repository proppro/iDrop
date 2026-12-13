# iDrop 公共配对服务

## 工作方式

Windows 通过出站 WebSocket 注册。手机扫描含有独立配对密钥的二维码，将连接信息加密后发给对应电脑。服务仅提供手机网页和转发短时的协商消息。文件、接收请求、确认和补发都走直连通道。连接建立后，配对服务可以离线。断线重连时需要服务恢复可用。

浏览器在首次成功后按电脑保存配对记录，收藏地址只保留设备选择标识。首次扫码所用链接包含密钥，不能公开。手机页面来自同一服务，因此必须信任网页发布者。服务商可见连接双方的网络地址、时间和房间标识。公开运营前应配置合理的流量和滥用限制，检查日志与免费额度。

## 本机验证

需要 Windows、WebView2、Edge、.NET 8 SDK、Node.js 和可用的 playwright-core。测试依赖为 miniflare 5.20261208.1。可在仓库根目录运行以下命令。

~~~powershell
dotnet publish iDrop.csproj -c Debug -o artifacts/debug
node pairing/build.cjs
node tools/verify-pair.cjs artifacts/debug
~~~

测试程序在回环地址启动 Worker 模拟器和独立的调试接收端。仅调试版支持 --qa --pair-local。设置环境变量 IDROP_PERF 为 64 可追加 64 MiB 的浏览器直传校验。测试只发送生成的数据，测试文件在调试目录的 qa 和 qa-peer 下。不要分发测试目录。

## 正式入口

项目维护者可用 Cloudflare Workers 与 SQLite 类型的 Durable Objects。先核对免费计划限制与访问地域，再决定是否上线。配对服务不要求购买域名。使用自己的专用 HTTPS 地址或稳定的 workers.dev 地址，避免混用其他应用的域名。

在 pairing 目录用 Wrangler 读取 wrangler.jsonc。构建命令 node build.cjs 会把页面资源和服务入口生成到 dist/worker.mjs。正式构建会把 pairing/public-origin.txt 复制到发布目录的 pair-origin.txt。维护者更换服务时，请将固定 HTTPS 根地址写入 pairing/public-origin.txt，末尾不含斜线、路径、参数或密钥。未提供该文件时，安装包保留局域网和临时入口。用户单独配置的 remote-origin.txt 优先。

长期保持服务来源不变。普通用户只需打开程序扫码。当前公共模式使用 STUN 辅助直连，未启用 TURN 或收费中转。部分运营商网络会限制连接，实际可用性须用不同网络上的手机与电脑验证。发布前应另测断线、休眠唤醒、Safari 网站数据保留、接收拒绝和流量用量。
