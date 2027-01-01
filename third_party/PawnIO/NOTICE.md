# PawnIO Modules · IntelMSR 0.2.3

Copyright (C) 2025 namazso. 本构建把上游未修改的 IntelMSR.bin 嵌入 Pulse.exe，仅用于读取 Intel 温度基准、封装热状态、RAPL 能量单位与封装累计能耗。Pulse 不分发或安装 PawnIO 驱动和 PawnIOLib.dll。

- [上游发布页](https://github.com/namazso/PawnIO.Modules/releases/tag/0.2.3) 与[对应源码](https://github.com/namazso/PawnIO.Modules/tree/0.2.3)。原始发布压缩包的 SHA-256 为 D260E038A592790FCA010CA7E0AACFAC8AB65ADCA3CC5880E8E817438B4C749C。
- IntelMSR.bin 的 SHA-256 为 ED41A0D0DE082F4668A9CACCB9681EBBAD97A8ED3452C41918DDA1EB454B77A9。程序包只包含程序内的资源，完整源码包另附同一份模块。
- IntelMSR.p 保留 LGPL-2.1-or-later 声明。许可全文见 [COPYING](COPYING)。include 下是带原始许可声明的 0BSD 头文件。上游不提供任何担保。
- 此目录包含该模块的源码、所需头文件、上游的说明、构建工作流和编辑器任务。上游构建指令见 build-upstream.yml，编译器来自同版本上游项目的 _pawn 目录。使用修改的模块时，按上游流程取得与目标驱动兼容的签名版本，再在 Pulse 源码中替换资源，核对接口、资源长度及摘要，重新构建。保留用户依据 LGPL 修改、重新链接与调试这些修改的权利。
- 本机构建仅接受已验证的 PawnIOLib.dll 2.2.0 x64，SHA-256 为 D71F62627D66983BB9F5B1C269F27BCD8C1B8A46E794377A6330F84C198F4443。已有安装升级后如二进制变化，须重新核验。详见 [PawnIO 模块使用说明](https://github.com/namazso/PawnIO.Modules/wiki/Using-PawnIO-Modules)。
