# NextUTAU Mobile

本目录是基于 [OpenUtau Mobile v2.0.10](https://github.com/vocoder712/OpenUtauMobile/tree/4488c34898ce610f26cb37108731282f3b3aaf5a) 的独立手机版。使用 .NET 10、Avalonia 12.2 和 OpenUtau 的合成内核，应用标识为 `org.nextutau.mobile`。与电脑版共用 USTX 格式，应用数据和声库目录彼此独立。原上游说明保存在 [README.upstream.md](README.upstream.md)。

## 首次使用

首次进入首页会显示新手引导。可以练习调整思考强度和音高线，选择是否配置 AI 或下载本地模型。练习不修改工程；跳过后可从「首页 → 齿轮 → 新手引导」重新打开。声库与存储设置在引导第一页。

**野狗 API · 官方 API 站推荐**。Agent 未配置模型时可直接点「注册账号」或「授权登录」。注册使用邀请码 `syqW`。授权后自动添加各组可用的对话模型并选好默认型号，跳过破甲版和生图型号。相同型号优先沿用已有的可用渠道，新添加的优先走 Auto，否则选已知倍率较低的组。草稿会保留，只有点击发送才会发出消息。

调用模型会消耗账号套餐或余额，应用没有单独的消费上限。请先核对分组倍率和价格。可从「模型服务与扩展」断开授权，Android 也可输入个人 API Key 自动获取模型列表。

在「模型参数」中可查看自动填写的展示名、上下文窗口、最大输出长度及思考强度。启动时会在后台检查野狗 API 的模型变动，并通过 models.dev 更新公开参数。同步保留手动修改。断网时使用缓存和内置目录。

ChatGPT、GPT 数字系列、Codex 和 o1、o3、o4 模型自动使用 OpenAI Responses 接口。其他模型沿用 Chat Completions。渠道需要支持对应接口。

1. 绝大多数近年的安卓手机安装 `NextUTAU-Mobile-android-arm64.apk`。`android-x64` 包用于 x86_64 设备和模拟器。两个 APK 最低 API 24，目标 API 36，均为本地签名测试版。更新需要保留相同签名。
2. 首页点击「二声部和声」或「圆舞曲旋律」。模板会建立可独立另存的四小节工程并选中主旋律。点播放可试听内置的 Aurora Vowels。它是数学合成的五个电子元音，默认音素器可使用小写 `a i u e o`。其他歌词请在「歌手」中安装并选择合适的声库和音素器。
3. 上排可切换编曲、钢琴卷帘、分屏和混音，拖动分隔手柄调节比例。手机竖屏下播放、回到开头、停止、撤销、重做和保存位于底部。宽横屏将走带和工程按钮移至顶部。点选声乐片段后可编辑音符，使用双指缩放。
4. 右上角「⋮」可保存、另存模板、导入音频与轨道、导出混音或分轨 WAV、导出多轨 MIDI。MIDI 携带音符、歌词、速度及拍号，继续调音请保存 USTX。项目引用的音频、模型和声库也要单独传到另一台设备。
5. 未授权所有文件时，可在应用内工作区读写，通过「首页 → 齿轮 → 沙箱文件管理」与系统文件选择器交换文件。外部声库目录和直接浏览全盘可选。清除数据或卸载前务必导出工程、伴奏和声库。

## 工程恢复和故障排查

- 开启自动保存后，Android 切到后台时也会尝试为有改动的工程写入恢复副本，不覆盖原工程。重启后可在首页打开副本，再另存为 USTX。系统强制终止时未写完的改动可能丢失。
- 遇到闪退或无响应，请重新启动应用，在「首页 → 齿轮 → 导出日志」中导出应用日志和 Android 崩溃日志。反馈时附上机型、系统版本和出错前的操作，分享前检查日志中的文件路径等个人信息。

## Windows 兼容层（Android，实验性）

使用 **32 位 x86 Windows UTAU 命令行重采样器**。这是 CLASSIC 的重采样步骤，继续用内置拼接器。无需另外安装 Windows、Termux 或桌面端，也不用连接电脑。转译器为可选下载，普通编辑与内置渲染不依赖它。

1. 首页齿轮或「⋮ → 导入」中打开「Windows 兼容层」。点「下载安装」查看来源并确认。两个固定版本包共约 107 MiB，建议预留 400 MiB 存储、1.5 GiB 以上可用运行内存，使用 Android System WebView 137 或更新版本。低内存设备可能无法启动。首次编译可能需要几分钟，测试中可以取消。
2. 也可用「离线安装」一次选择下方两个未经修改的 npm `.tgz` 原包，保留原文件名，勿解压。安装前校验长度和 SHA-256，解包后校验运行文件。安装后本地运行，不向转译器开放设备目录或外部网络。
3. 点「导入 EXE 或 ZIP」。选择可信的原生 PE32 控制台程序，或包含一个 EXE 及同级 32 位 DLL、配置或说明的 ZIP。最多套一层文件夹，总体及解压后均不超过 64 MiB。确认后点「测试」，实际使用内置元音进行一次 Windows 重采样。可直接用配套的 `Aurora-Win32.zip`，它是演示命令行接口的小型重采样器。
4. 在一个 **UTAU Classic 声库** 的声乐片段上，打开「⋮ → 编辑 → 轨道渲染设置」。渲染器选 `CLASSIC`，重采样器选 `Win32/…`，拼接器保留 `convergence`，点「应用」。工程保存该程序的内容标识，换机请导入完全相同的包。管理面板可以单独移除程序或卸载转译器。

| 可选下载 | SHA-256 |
|---|---|
| [Boxedwine WebAssembly 26.1.0-2](https://registry.npmjs.org/@ai-ecoverse/wasm-boxedwine/-/wasm-boxedwine-26.1.0-2.tgz) | `15f61145b4baa5e295a52237e5de185709fda5f615e79742efd70a09c67e7fa6` |
| [TinyCore 15 / Wine 11 文件系统 48.0.0-1](https://registry.npmjs.org/@ai-ecoverse/boxedwine-fs/-/boxedwine-fs-48.0.0-1.tgz) | `326bba2cbd8d89401bb0eec66c1f853ca155d8dc2e4446bb9f74648abb8a0319` |

程序接收一个 WAV 和标准 UTAU 参数，须能写回 44.1 kHz 的 PCM 或 Float WAV。单个输入样本上限 32 MiB，输出上限 64 MiB。虚拟环境按程序隔离，串行运行，空闲约 45 秒后释放。程序使用的额外频率文件或缓存可能需要由它自行重建。依赖额外安装器、图形界面、联网、设备驱动、外部拼接器或特殊运行库的引擎可能无法工作。当前拒绝 x64、ARM、图形子系统 EXE 及托管 EXE。只安装来源可信的程序。Boxedwine 的 GPL 源码包和许可、Wine 文件系统及其组件的许可和来源说明会随运行库保存在设备上。

## 托管渲染器插件

通过「首页 → 齿轮 → 导入渲染器」或「⋮ → 导入 → 导入渲染器」选择兼容 .NET 10 的单个 DLL 或含一个 DLL 与说明文档的 ZIP，上限 32 MiB。类需要公开、具有公共无参构造、实现 `OpenUtau.Core.Render.IRenderer` 并标注 `RendererAttribute`，优先使用 AnyCPU。程序在加载前先检查 PE 和程序集元数据。原生 Windows DLL、额外依赖和普通音素器不适用于此入口。

插件拥有和应用相同的权限。只确认信任自己核实过的来源，保存后完全退出应用再启动。在兼容的声库轨道中打开「轨道渲染设置」选择新渲染器。「插件管理」中可以禁用或卸载。配套 `Aurora-Warm.zip` 会在 Classic 类型歌手的列表中显示为 `Aurora Warm`。它直接使用 Worldline-R 并柔化高频。两个示例的源码位于 [Examples](Examples)。

## 调音、Agent 和音频

- 选择声乐片段，点波形图标或「⋮ → 编辑 → 智能调音」。可生成离线音高线、应用耳语、长音颤音、连音滑音、微调音分以及写入表情渐变。没有选区时需明确勾选整段。原有音高默认保留，工具结果可撤销。支持项取决于音源和渲染器。
- 在「智能音高线」切换轻柔、自然或有力，预览首个可处理音符的偏移和峰值。已有颤音不会再叠加尾颤。想重画选区时勾选「覆盖已有 PITD 曲线」。
- 在「智能调音 → 智能张力曲线」按乐句预览 TENC。提高基础张力让声音更紧实，加大收尾放松让句尾更柔和。默认保留已有张力，可在本机离线使用。
- 在「智能调音 → AI 重录」选音高、音色、时值、发音或重录全部。时值调整音素入点，发音调整咬字和声库支持的别名。重录全部只处理目标范围内可用的维度，整次操作可一次撤销。再次重录同一区域时可勾选允许替换。
- 点 AI 重录后，所选模型会收到目标音符的音高、时长和连音关系。发音及全部重录还会发送对应歌词和音素，可能产生模型费用。也可以在 Agent 中要求「给选区生成自然张力曲线」或「先预览选区的全部重录，不要写入」。
- 在助手中点「音高线」或输入 `/音高线`，可以读线、自动生成、按控制点画线或用公式调音。选好音符后试试「把选区已有的起伏放大到 1.4 倍，先预览，不写入」。草稿可编辑，发送后才调用模型。
- 公式中 `p` 是原 PITD 音分，`t` 是进度（0 到 1），`s` 是实际经过的秒数。用 `p*1.4` 放大原线，或用 `p+25*sin(tau*5*s)*sin(pi*t)` 加一段淡入淡出的颤音。按音符编辑会逐音重新计时，也能指定片段内的起止 tick 连续绘制。
- 星形按钮打开智能助手，可附加所选音符或进入「从音频扒谱」。使用在线模型前，请检查服务地址、要发送的内容和操作权限。不要把密钥、工程和日志提交到仓库。
- 「首页 → 齿轮 → 本地模型资源」按需下载并校验模型。助手使用 RMVPE 扒谱，可先分离人声，预览后再写入工程。也可单独导出人声或伴奏 WAV。
- 选择音频片段后可分离人声或伴奏。首次需确认下载约 64 MiB 的 UVR 模型并校验，音频在本机处理，结果新增轨道，可撤销。GAME 扒谱、RMVPE、DiffSinger、HifiSampler 等各自需要相应模型或依赖。未打包外部歌手和这些模型权重。

## 构建

Android 解决方案为 [NextUTAU.Mobile.slnx](NextUTAU.Mobile.slnx)。Windows 需要 .NET SDK 10.0.4xx、Android 工作负载、Android SDK API 36、Build Tools 36.1、NDK 30.0.16248370、JDK 21、Python 3.12 和 Git。初次构建联网还原依赖并编译原生组件。设置 `ANDROID_HOME` 和 `JAVA_HOME` 后运行以下命令。

```powershell
dotnet workload install android
./build-android.ps1 -Arch arm64
./build-android.ps1 -Arch x64
```

已有 `artifacts/native/<rid>/` 下对应架构的两个 `.so` 和原生许可时，可以使用 `-ReuseNative`。脚本的 `-Sdk`、`-Jdk`、`-Ndk`、`-DotNet` 可指定独立工具路径。原生构建方法见 [native/README.md](native/README.md)。输出位于 `output`，脚本按架构生成 APK 和 SHA-256。若改变 .NET Android JNI 注册或 AOT 选项，请先清理 Android 中间输出再重建。公开发布需换用自己的长期签名证书。

### GitHub Actions

[Android CI/CD](https://github.com/heibaiya-dev/NextUTAU.Mobile/actions/workflows/build-android.yml) 在合入 `main` 前检查 PR 的模拟合并结果。推送到 `main`、推送 `V` 或 `v` 加数字开头的标签，以及手动运行时，也会从源码编译原生库，分别构建、验签并保存 ARM64 和 x64 APK。Actions 里的测试包和 SHA-256 保留 7 天。测试签名随运行器变化，不能当作正式版覆盖安装。

正式签名默认关闭。维护者需在 Actions Secrets 配置 `ANDROID_KEYSTORE_BASE64`、`ANDROID_KEY_ALIAS`、`ANDROID_KEYSTORE_PASSWORD` 和 `ANDROID_KEY_PASSWORD`，并将仓库变量 `ANDROID_RELEASE_SIGNING` 设为 `true`。发布前先更新 `Directory.Build.props` 的版本和递增的 `BuildNumber`，再推送新版本标签。两个架构都成功后，独立任务才会重新签名并创建 Release 草稿，核对后手动发布。不要把签名文件或密码提交到仓库。

已保留独立 iOS 工程和品牌资源。iOS 需要 macOS、Xcode 与相应签名，本次未生成 IPA。Android 专用的动态渲染器与 Windows 兼容层不在 iOS 启用。

许可与改动范围见 [NOTICE.txt](NOTICE.txt)、[LICENSE](LICENSE) 和 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
