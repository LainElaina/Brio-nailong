# Brio 奶龙版 国服版

基于 [Etheirys/Brio](https://github.com/Etheirys/Brio) 的 6e2f561，合入 [MeowZWR/Brio 国服版](https://github.com/MeowZWR/Brio/tree/0.8.0.13-cn) 的 12d1080。主仓库保留官方 Brio.API 子模块和工作流。VFX 功能的原开发者是 **Crescent**。[README 中的批量拍摄流程与环境设置建议](README.md#first)也由 Crescent 提供。0.8.2.0 的特效和缩略图逻辑基于用户提供的 BrioVfx-IconFix-1111-1207.7z 中的程序集反编译、整理和适配。原包未附原始工程，移植后的行为需要游戏内对照验证。

## 加载与回退

各版本保留内部标识 Brio 和 /brio 命令，以兼容既有 IPC 和配置。原版、基础版、VFX 版每次只启用一个。

1. 退出集体动作，备份国服 Dalamud 配置目录内的 Brio.json 和 Brio 文件夹，保留原场景副本。首次启动可能把表情收藏写到 EmoteFavorites.json。
2. 停用原版 Brio。在国服 Dalamud 的开发插件设置中添加所选版本解压目录下的 Brio.dll，保存后在开发插件列表启用 Brio 奶龙版。保留同目录内的依赖、runtimes 和 tools。不要覆盖原版安装目录。
3. 输入 /brio 打开窗口。0.8.1.0 用于验证中文界面、发型、面彩、状态图标和旧场景。0.8.2.0 包含基础版功能，另有特效拍摄和物体缩略图。
4. 回退时先停止拍摄并退出集体动作，停用当前开发插件，移除该开发路径，改用基础版或重新启用原版。旧版可能无法识别新增的三种绑定特效，请使用旧场景副本。如需恢复旧配置，在游戏退出后还原备份。

## 0.8.2.2 奶龙版验收

- 确认标题为 Brio 奶龙版 [v0.8.2.2]。在动画控制中选星芒雪橇，加载后检查主座骑姿、星芒铃铛 15086、独立暂停和还原坐骑。试用无名坐骑 #131 查询炮击。
- 在目标特效中分别选择施放者和目标。用支持双端绑定的资源测试移动、换绑、复制、重播和保存读取。再测试只有一个角色的旧场景。
- 在世界物体中勾选在线预览，悬停 aqa_c1_m0005_0a。核对同名模型、缺图、国服装备图标以及关闭在线预览后的行为。安装包保留 PhotoSauce 依赖和原生解码库。
- [完整操作与限制](README.md#lookup)。离线验证覆盖索引和安装包，游戏内的骨骼、特效和实际窗口需在集体动作里验证。

## 0.8.2.1 资源目录与动作验收

- 在物体目录的世界物体、特效、场景组中分别搜索 .mdl、.avfx 和 .sgb，检查收藏和最近使用。只在测试场景生成资源。
- 在混合动作搜索中选「技能 → 坐骑」，查魔导加农炮（技能 2434）。核对主动作 1752、起手 130 和命中 2216。若隐藏了起始动作，先关闭漏斗过滤。详见[动作与资源检索](README.md#lookup)。
- 清空拍摄队列后分别导入待补图列表，核对特效 7,386 条、模型与场景组共 8,916 条。导入后无需启动整批拍摄。

## VFX 验收

- 进入集体动作，在世界物体目录选择自动、角色、状态或目标模式。先选一个名称唯一的角色，生成一条特效，测试隐藏、重播、复制、换绑、删除和场景另存再加载。缺失或重名的已保存目标会跳过绑定并写日志。
- 在主窗口点击「特效拍摄」，先添加单条 .avfx 路径，选择新的空输出目录。检查生成结果、取消任务后相机和环境是否恢复，以及原有物体是否仍在。批量导入只填充清单，需另行开始拍摄。不要直接在重要场景或已有素材的目录中进行首次验证。
- 「物体缩略图」支持 .mdl 和 .sgb。录制期间可隐藏 Brio 窗口。窗口捕获模式可能包含其他窗口内容，导出后请先检查再分享。
- 大版本更新后需重新验证客户端兼容性。角色特效依赖游戏原生接口，挂钩不可用时跳过绑定特效。离线测试不覆盖真实客户端、游戏内画面与原生调用。

## 本地构建

在 PowerShell 7 中运行下列命令。需要 Windows x64、.NET 10 SDK、Dalamud 国服 API 15 开发文件和已初始化的 Brio.API 子模块。构建脚本优先使用当前用户的 %LOCALAPPDATA%\Microsoft\dotnet，默认读取 %APPDATA%\XIVLauncherCN\addon\Hooks\dev。可通过 -DalamudHome 传入其他 API 15 目录。

~~~powershell
.\build-cn.ps1
~~~

输出在仓库同级的 release 文件夹。基础版对应提交 6eae8e20。VFX 版构建时会下载并校验 libwebp 1.4.0 的 x64 工具，随包附 COPYING、PATENTS。可选的 MP4 功能使用本机 FFmpeg，请将 ffmpeg.exe 所在目录加入 PATH 后重启启动器和游戏。无须手动复制旧插件 DLL。

## 离线验证

从仓库目录运行。最后一个参数是本机 FFmpeg 路径，省略时只验证 WebP 及其他不依赖 FFmpeg 的功能。测试目录用于解压和生成临时媒体。

~~~powershell
$sdk = "$env:LOCALAPPDATA\Microsoft\dotnet"
$env:PATH = "$sdk;$env:PATH"
$env:DOTNET_ROOT = $sdk
$test = Join-Path $env:TEMP ("BrioNailong-" + [guid]::NewGuid())
dotnet run -c Release --project Tests/PackageCheck -- ..\release\BrioNailong-CN-0.8.2.2-r2.zip $test (Get-Command ffmpeg.exe).Source
~~~
