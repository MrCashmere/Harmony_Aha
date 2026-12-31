# 来源与使用范围

本项目研究在 Android 上接收华为手机的移动数据。与华为、Magisk、KernelSU 及上游作者没有隶属关系，也没有取得官方认证。

本目录属于 [Harmony_Aha](https://github.com/MrCashmere/Harmony_Aha)。请先阅读仓库的[许可范围](../LICENSING.md)与[完整条款](../LICENSE)。根目录许可仅覆盖声明中有权许可的新增内容。上游实现、既有移植代码及第三方组件各自保留原有权利归属。构建脚本将两份仓库声明随模块 ZIP 和 APK 一起提供。

协议实现来自 [flypigJ/commshare](https://github.com/flypigJ/commshare/tree/4906834406aadac195937849d564a86b079ae90c)，固定版本为 `4906834406aadac195937849d564a86b079ae90c`。在该提交未找到覆盖整个项目的授权文件。公开可读不代表获得再发布许可。适配源码包仅包含本项目编写的适配层、取源与构建脚本、测试和说明，不附上游源码副本。自建 APK 会编入所选的上游实现。实验构建仅供在自己有权使用的设备上做本地互操作性研究。分发任何包含原实现的产物前，请先确认授权并保留相应声明。

工具会把构建时用到的 .NET、.NET for Android、Bouncy Castle、Go、gVisor 和 Go 依赖的许可文本随 APK 存入 `assets/notices.txt`。其中第三方许可仅适用于对应组件。未使用上游图标、Npcap、Wintun、Windhawk 或 Windows 运行环境。
