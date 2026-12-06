# 1.4.9 场景脚本编译缓存实测

2026-09-07，本机 VaM 1.22.0.13。已部署 `AllPackagesLinker.dll` 1.4.9。

## 结果与计时口径

每次均启动新的 VaM 桌面进程（`-vrmode None`），从 APL 发起加载计时，到 VaM 首次稳定结束 `isLoading`；不包含程序启动，也不包含之后 4 秒的结构核对等待。保留现有纹理、Timeline、操作系统文件缓存，因此属于进程重启测试，不是磁盘全冷测试。两边均为完整场景模式，关闭“初始关闭的 CUA 按需加载”，核对全部源 Atom UID。

| 场景 | 关闭脚本编译缓存 | 缓存命中 | 耗时减少 | 核对数量 |
|---|---:|---:|---:|---|
| CuddleMocap.Discarded-002-April-Lap-Dances.1 | 19.905 秒 | 13.794 秒 | 30.7% | 40 Atom / 2 Person |
| VirtAmateur.Scene_14_Foursome.1 | 24.935 秒 | 18.497 秒 | 25.8% | 27 Atom / 4 Person |

第一组 LateRestore 从 7.880 秒降至 1.839 秒；第二组从 7.803 秒降至 2.359 秒。Atom 创建分别约 8.2 秒、11.3 秒，变化很小，说明这次收益主要来自避免重复编译脚本。

首次为新脚本建立缓存仍需编译：四人场景首次测试 22.485 秒，7 次写入、4 次命中；随后双人场景 18.317 秒，7 次写入、4 次命中（包含已由四人场景缓存的 PostMagic）。跨重启命中测试两组均为 11 次命中、0 次重新编译写入。收益取决于场景的脚本数量和缓存命中率，不能外推为所有 VAR 固定提速 26–31%。

## 修改范围

- 新增 `AllPackagesLinkerScriptCache.cs`，在原生 `DynamicCSharp.Compiler.McsMarshal.CompileFiles` 挂接 Harmony 缓存。VaM 的编译锁、编译状态管理、安全检查、程序集加载、每个脚本的初始化仍经过原有外层代码。
- 以源文件路径、顺序、内容 SHA256、编译参数、输出程序集前缀、运行时、VaM 核心、MCS 编译器和引用 DLL 指纹生成缓存键。源文件同大小、同修改时间的内容变化也会使缓存失效。
- 每次缓存加载用 Mono.Cecil 生成新的程序集名称，避免旧 Mono 合并程序集后让不同 Atom 共享静态字段；原有名称前缀保留。
- 调试符号编译、错误/警告结果、不支持的输入不缓存。损坏缓存或读取异常回退原编译；单个缓存产物最多 32 MiB。
- 默认开启“缓存脚本编译结果”。缓存存放在 `Saves/PluginData/AllPackagesLinker/script-compile-cache/`，纳入“清除非必要”，不参与启动全库扫描。
- 增加只在 `APL_COMPONENT_PROFILE=1` 时启用的逐组件性能记录。`APL_SCRIPT_CACHE_DISABLE=1` 可临时关闭缓存做对照。

## 验证及边界

- 两组均核对全部源 Atom UID、人物数量、脚本 URL 和控制器数量；与关闭缓存的对照一致。双人场景 11 个插件条目 / 19 个控制器；四人场景 13 个条目，其中 2 个原本缺失的 Easy Gaze 脚本仍无控制器，其余 11 个条目共 20 个控制器。
- 在实际 VaM Mono 中，对同一编译产物生成两个独立身份并加载，验证静态字段互不影响，且不影响原程序集，测试通过。
- 单独验证内容、选项、程序集前缀、依赖更新导致缓存失效，缺失源文件回退，持久化读取、错误键及损坏数据检测，测试通过。
- 启动修复回归通过：3 个曾触发 ZIP 编码异常的真实 VAR 可解析，缩略图缺失不再使元数据索引失效，文件大小/时间变更仍使索引失效。
- 加载阶段未新增独有错误消息；环境原本有缺失服装、Morph 和包依赖等错误。控制器数量检查不等于所有第三方脚本功能正常，未做完整动画、画面或 VR 交互验收。
- 个别测试出现 Hub SSL 请求失败，以及退出阶段 BrowserAssist / TittyMagic 的空引用或对象销毁错误，比较文件分别记录。BrowserAssist 的相同退出错误也存在于未启用缓存的历史基线 `baseline-cuddle-2`、`baseline-foursome-final`，没有把这些错误当成编译缓存通过的依据。
- 本次未修改 VaM 核心 DLL 或原始 VAR。测试结束后移除临时测试插件，配置文件恢复为测试前的原始字节，VaM 测试进程已退出。启动全库扫描继续关闭。

原始日志在 `_build/bench/atom-load-20260906/`：

- `baseline-cuddle-final` 对 `candidate-cuddle-hit-final`，结果 `comparison-cuddle-final.json`。
- `baseline-foursome-verified` 对 `candidate-foursome-hit-final`，结果 `comparison-foursome-final.json`。
- 各运行目录保留 `Unity.log`、`BepInEx.log`、配置快照及 DLL 校验记录。基线使用开发过程中的 1.4.9 且强制关闭缓存；最终版本增加了调试输入回退及编译器指纹，这些代码在关闭缓存时不执行。

## 备份与回退

修改前备份：`D:\Game\Virt A Mate1.22.0.13\Back\Codex-AtomLoad-20260906-233716`。

包含原插件 1.4.8、VaM 核心 DLL、主源码、README、配置、索引及收藏/默认项。`manifest.json` 和 `source-config-manifest.json` 记录校验值；备份 DLL 已再次校验。

只需停用优化时，在 APL 设置中关闭“缓存脚本编译结果”。若要回退运行文件，关闭 VaM 后用 PowerShell 执行备份目录内的 `Restore-VaM.ps1`；脚本会校验并恢复核心/插件 DLL，不恢复源码或用户数据。原配置和源码另存于同一备份目录。

最终插件 SHA256：`8DF46AA247B133562CCC08A53D0439ED266BADF0E919224B1E33E191C792EE31`。

VaM 核心 SHA256（与修改前相同）：`30830F4331E32CA9A6D35D230FAA71E6CAE3119DF4FBCB9BAB8306C8BEB96C2A`。

剩余主要耗时是 Person/Atom 创建；继续优化应单独测量 prefab 读取、人物形态/皮肤构建及 CUA 实例化，不能直接通过并行调用 Unity 对象 API 来消除这些耗时。
