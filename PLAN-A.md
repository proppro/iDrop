# A 方案 · 原生 AirDrop 研究

目标是保留 iPhone 原生隔空投送列表、电脑持续上网及原有 Wi-Fi 环境。隔空投送的 AWDL 与 iDrop 的局域网 HTTP 传输是两种独立路线。iDrop 不启动 nekodrop，不修改网卡驱动或路由器。

原生方案需要按网卡、驱动和接入点加密方式验证并发能力。原厂驱动能上网并不代表能提供 AWDL 接口。重新评估时优先核对上游兼容性、新版驱动能力、受支持的独立无线网卡或独立有线网络。验收需要 iPhone 原生设备列表、收发成功、传输期间网络连续的真实记录。

[上游设计](https://github.com/zheznanohana/nekodrop/blob/main/docs/DESIGN.md) · [兼容性](https://github.com/zheznanohana/nekodrop/blob/main/docs/COMPATIBILITY.zh-CN.md)

