# 硬件监控浮窗（Hardware Monitor）

> 一个常驻桌面的**半透明悬浮窗**，实时显示 CPU / 内存 / 显卡 / 硬盘 / 游戏帧率
>
> 免安装 · 单文件 exe · 原生 WinForms · 低资源占用

![硬件监控浮窗](docs/screenshot-crop.png)

> 实测：CPU **21% / 62°C** ｜ RAM **94%**（14.6/15.4 GB）｜ GPU **16% / 49°C**（显存 7/12 GB）｜
> 硬盘 **12% / 40°C**（586/1401 GB，读写 2.86 GB/s）｜ 游戏帧率 **427 FPS**

<details>
<summary>看它在桌面上的样子（原图）</summary>

![在桌面右下角的样子](docs/screenshot.png)

</details>

## 功能

| 行 | 显示内容 |
|---|---|
| **CPU** | 使用率 % + 温度 °C（数据源异常时标橙提醒 `⚠CPU`） |
| **RAM** | 使用率 % + 已用 / 总容量（GB） |
| **GPU** | 使用率 % + 温度 °C + 显存已用 / 总量（GB） |
| **DISK** | 活动率 % + 硬盘温度 °C + 总容量占用（GB）+ 实时读写速度 |
| **FPS** | 当前前台程序的帧率（由 PresentMon 采集，全屏/DX/Vulkan 游戏有效） |

**交互**

- **左键拖动**：移动位置，靠近当前显示器边缘自动吸附（支持多显示器跨屏自适应缩放），自动记住上次位置
- **浮窗右键菜单**：锁定 / 解锁（锁定后鼠标穿透，打游戏不挡操作）、当前屏缩放（主/副屏独立记忆）、移到副屏、重启 HWiNFO、退出
- **系统托盘图标**：双击显示/隐藏浮窗，右键支持锁定、当前屏缩放、移到副屏、重置位置、重启 HWiNFO 数据源、一键开关「开机自启（免 UAC）」、退出
- **图层保持与单实例保护**：支持 Per-Monitor DPI 清晰缩放，在副屏 TopMost 伴随窗口（如智能时钟）上层自动保持置顶且不抢焦点；重复启动不会堆叠多个浮窗

## 环境要求

| 要求 | 说明 |
|---|---|
| Windows 10 64 位 / Windows 11 | 需要 .NET Framework 4.8 —— **Win10 1903+ 与 Win11 已内置**，无需另外安装 |
| 管理员权限 | 读取传感器与 ETW 帧率需要，**每次启动会弹一次 UAC**（可用托盘菜单开启免 UAC 开机自启） |
| HWiNFO | 温度数据来自 HWiNFO 共享内存。**本仓库不附带 HWiNFO**（第三方软件不允许再分发）。<br>启动时会自动在 `HWiNFO\`、同目录及上级目录查找已有的 `HWiNFO64.exe` 并就地补全 `SensorsSM=1`；若仍缺失，会先尝试自动下载或弹窗引导选择 zip 自动解压安装 |
| PresentMon（可选） | 帧率显示需要它（Intel 开源，MIT 许可），可从 [PresentMon 仓库](https://github.com/GameTechDev/PresentMon) 获取放到程序同目录；**Releases 里的便携包已附带** |
| 显卡驱动 | 温度/占用走 HWiNFO，支持 NVIDIA / AMD / Intel；显存读数 NVIDIA 走 `nvidia-smi`（独显休眠时不调用，避免反复唤醒耗电），其它厂牌走 HWiNFO + 注册表 |

## 使用

```
硬件监控便携版\
├── 硬件监控.exe        ← 双击运行
├── PresentMon.exe      （可选，帧率）
└── HWiNFO\
    ├── HWiNFO64.exe    （自行下载放入，或放在上级 HWiNFO\ 目录）
    └── HWiNFO64.INI    （仓库/程序自动生成，已预设共享内存模式）
```

1. 双击 `硬件监控.exe`，允许 UAC
2. 如果缺 HWiNFO，程序会引导你获取（自动下载 / 选中已下载的 zip 自动解压并写好配置）
3. 如果本机已开着 HWiNFO 且共享内存可用，程序会**直接复用**（不强杀）；否则自动在后台拉起 HWiNFO64（退出时仅清理自己拉起的实例）
4. 浮窗出现在屏幕右上角（后续自动记忆位置），拖动即可移动

**免 UAC 开机自启**：右键托盘图标 → 勾选「**开机自启（免 UAC）**」，程序会自动创建最高权限登录任务（任务计划程序 `HardwareMonitorOverlay`），再次取消勾选即可移除。

## 构建

**不需要安装 .NET SDK** —— 用 Windows 自带的 C# 编译器即可：

```bat
build.cmd
```

或直接：

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

产物：`dist\HardwareMonitor.exe`（可按需重命名为 `硬件监控.exe`）。
用 Visual Studio 打开 `src\HardwareMonitor.csproj` 也可以编译（目标框架 `net48`）。
CI 见 [`.github/workflows/build.yml`](.github/workflows/build.yml)（每次 push 自动编译并上传产物）。

## 数据来源

| 数据 | 来源 |
|---|---|
| CPU / GPU / 硬盘温度、活动率 | HWiNFO64 共享内存（`Global\HWiNFO_SENS_SM2`） |
| CPU 占用 | 优先 HWiNFO `Total CPU Usage`，取不到时回退 Windows 性能计数器（PDH） |
| 内存使用率与容量 | .NET `ComputerInfo`（系统 API） |
| 硬盘读写速度与总容量 | 持久化 Windows 性能计数器（PDH）+ `DriveInfo` |
| 显存已用 / 总量 | NVIDIA 走 `nvidia-smi`（独显休眠时跳过）；其它厂牌走 HWiNFO 显存读数 + 注册表总量 |
| 帧率 | PresentMon（ETW 事件跟踪，超过 3 秒无帧提交自动归零为 `-- FPS`） |

## 已知限制

1. **多平台靠「规则表 + 数值合理性校验」，不是驱动级枚举**。已覆盖：
   - Intel CPU 温度：`CPU Package`（Enhanced / DTS 组）、逐核 `P-core N` / `E-core N`
   - AMD CPU 温度：`CPU (Tctl/Tdie)`、`CPU (Tctl)`、`CPU (Tdie)`、`CPU Die (average)`
   - CPU 占用：`Total CPU Usage`（Intel/AMD 通用），取不到时回退 Windows 性能计数器
   - NVIDIA：`GPU Core Load`、`GPU Temperature`；Intel/AMD 显卡：`GPU Core Temperature`、`GPU Total Usage`、`GPU D3D Usage`
   - **开发机是 Intel Core Ultra 9 290HX + RTX 5070 Ti Laptop**，AMD 分支是按 HWiNFO 通用标签预置、**尚未在 AMD 真机验证** —— 若读数不对欢迎提 issue 并附上 HWiNFO 传感器名称。
2. **混合显卡笔记本上，独显休眠时 GPU 行显示 `--`（不再回退核显）**：检测到 `dGPU` 传感器组时只认独显，避免拿核显占用冒充独显；独显休眠时也不会调用 `nvidia-smi`，防止反复唤醒独显耗电。纯核显机器会自动读取核显。
3. **显存**：NVIDIA 走 `nvidia-smi`；其它厂牌用 HWiNFO 显存读数 + 注册表总量。取不到统一显示 `--`，不会出现 `NaN`。
4. **必须管理员权限**：手动启动会弹 UAC；如需免 UAC 开机自启，直接通过托盘菜单开启即可。
5. **未签名**：首次运行可能有 SmartScreen「未知发布者」提示，选「仍要运行」即可。
6. **HWiNFO 免费版的共享内存有时限**（社区反馈约 12 小时）：程序看门狗会检测共享内存消失或 `poll_time` 停滞并自动重启 HWiNFO 恢复（也可从托盘手动点「重启 HWiNFO 数据源」）；购买 HWiNFO Pro 可彻底解除限期。
7. **FPS 仅在全屏独占游戏 / DirectX / Vulkan 程序里有数**，桌面与普通窗口应用显示 `-- FPS`。

## 已完成

- [x] **自动获取 HWiNFO**（v1.1.0）：缺失时尝试自动下载或弹窗引导选择 zip 自动解压安装，并自动补齐 `HWiNFO64.INI`
- [x] **多平台传感器适配与显存兜底**（v1.2.0）：规则表覆盖 Intel / AMD CPU 与三厂显卡，异常值统一显示 `--`
- [x] **数据源健壮性与独显策略修正**（v1.3.0）：多路径查找 HWiNFO、就地修补 `SensorsSM=1`、看门狗自愈（含 `poll_time` 停滞检测）、有独显只认独显不退核显、修复 `0%` 负载被误过滤及 `Usage|Load` 匹配漏洞
- [x] **性能与体验全面优化**（v1.3.0）：后台异步采样（消除 UI 卡顿与每 2 秒 31 MB 共享内存大对象分配）、独显休眠不调用 `nvidia-smi`、FPS 过期自动清理、不强杀已有 HWiNFO、退出清理自启实例、系统托盘图标 + 一键免 UAC 开机自启、多显示器边缘吸附 + 位置记忆 + 单实例保护

## Roadmap

- [ ] **在 AMD 真机验证规则表**（AMD CPU / AMD 显卡 / 更多 Intel 代次）
- [ ] 主题 / 字号 / 透明度 / 显示项自定义
- [ ] 可选：不依赖 HWiNFO 的传感器后端

## 许可

- 本项目代码按 **MIT** 许可发布，见 [LICENSE](LICENSE)
- 第三方程序（HWiNFO、PresentMon）的说明与再分发注意见 [NOTICE.md](NOTICE.md)
- 本项目**不是 HWiNFO / Intel / NVIDIA 官方产品**，与它们没有隶属关系

## 致谢

- [HWiNFO](https://www.hwinfo.com/)（REALiX s.r.o.）—— 提供传感器共享内存
- [PresentMon](https://github.com/GameTechDev/PresentMon)（Intel）—— 提供帧率采集
