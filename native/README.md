# 原生构建

## NextUTAU Mobile：直接编译 Android 动态库

在移动端仓库根目录运行，要求 Python 3.12+、Git 和 `android-ndk-version.txt` 对应的 NDK。
脚本优先使用 `--ndk`，其次为 `ANDROID_NDK_HOME`，默认查找 `.local/android/ndk/<版本>`。

```powershell
python native/build_android.py
# 或显式指定任意安装目录下的 NDK：
python native/build_android.py --ndk "D:\Android SDK\ndk\30.0.16248370"
# 仅构建 ARM64，限制并行编译数量：
python native/build_android.py --rid android-arm64 --jobs 2
```

默认生成 `artifacts/native/{android-arm64,android-x64}/` 下的 `libworldline.so`、`libopum_game.so`，
以及两个架构共用的 `artifacts/native/THIRD-PARTY-NOTICES.txt`。构建 Android 项目时添加
`-p:NextUseLocalNative=true` 以使用这组产物，否则仍采用下述上游 Bazel 入口。
两库使用 Android API 24、16 KiB ELF 段对齐和静态 libc++；GAME 使用 CPU 后端，模型需另行提供。
首次构建从两个 `MODULE.bazel` 读取归档地址及 SHA-256，校验后缓存到 `.local/native-tools/downloads/`。
后续可离线重建。此入口不调用 Bazel，不要与下述 Bazel 构建同时写入同一 RID。

构建使用 [OpenUtau Mobile v2.0.10](https://github.com/vocoder712/OpenUtauMobile/tree/4488c34898ce610f26cb37108731282f3b3aaf5a/native)
中的 `upstream_cpp`、`game/game_bridge.cpp` 和 WORLD、libpyin 补丁。仅此入口使用 `android/spline.h`
独立实现的自然三次样条计算张力，不下载或链接原 Bazel 路径的 GPL 样条库。
`game.cpp` 的固定归档中 `LICENSE` 仅写有 `../LICENSE`；按其 [README](https://github.com/KakaruHayate/game.cpp/blob/97f92770704c154e1af4a9b3066b7701041dbc38/README.md#license)
采用与 [GAME](https://github.com/openvpi/GAME/blob/main/LICENSE) 相同的 MIT 许可，原文保存在 `android/LICENSE.GAME.txt`。
该直接入口的原生库按所用 MIT、BSD、MIT-0、Apache-2.0 和 LLVM 例外条款可再分发；发布库或 APK 时
请随附上述声明，保留各版权与许可文本。此说明不适用于其他构建路径、外部模型或音库。
升级上游时同步核对 `game/game.BUILD`、`game/ggml.BUILD` 和 `upstream_cpp/worldline` 的源文件、选项及许可。

## 上游 Bazel 构建

六个平台入口只导入 `NativeBuild.targets`，共同使用 `build.py`、`.bazelrc`、`.bazelversion`。
Worldline 和 GAME 的源码与 Bazel 依赖分别位于各自目录；冻结的 `upstream_cpp` 不修改。

## 参数来源

- 项目的 TFM、`RuntimeIdentifier(s)`、`Configuration` 和 SDK 解析结果决定构建目标。
- 共同的 C/C++ 编译选项放在 `.bazelrc`，沿用原有的优化构建，Debug/Release 共用算法与浮点选项。
- Android NDK 版本由 `android-ndk-version.txt` 指定。SDK 解析安装根目录，两个库使用同一路径。
- 两库共用 `android-ndk-inputs.patch` 收窄 NDK 工具链输入；系统头文件由编译器 `-MD` 结果记录实际依赖，运行库按 ABI 和 API 选择。
- Android 原生动作使用本地执行策略，直接访问所选 SDK；Linux 构建机同样无需把整个 SDK 头文件树复制进沙箱。
- iOS、Browser 的静态工具链使用项目所选的系统 SDK 或 .NET 工作负载，最低系统版本与 WASM 特性跟随项目。
- Python 读取 MSBuild 生成的 `.inputs` 文件，不另设 RID、SDK 路径或编译开关默认值。

## 构建与增量

```mermaid
flowchart LR
    P[项目 / SDK 参数] --> I[每库每 RID 的输入列表]
    I --> M[MSBuild 增量判断]
    M -->|输入变化| B[Bazel build]
    B --> W[按内容变化安装库]
    W --> S[记录成功时间戳]
    M -->|输入未变| C[注册平台打包项]
    S --> C
    C --> D[SDK 编译 / 打包 / 安装]
```

SDK 内层和 Install 使用相同输入时，不启动 Python 或 Bazel。原生产物位于
`artifacts/native/<RID>/`；Debug/Release 共用原生库，Bazel 工作副本和对象缓存保留在 `artifacts` 下。
时间戳只表示输入已成功处理；手工修改或删除生成产物后使用 Clean/Rebuild。
Clean/Rebuild 会使原生成功记录失效，Bazel 仍能复用已有对象缓存。

正常构建只执行 Bazel `build`，不运行 `cquery/aquery/info`、许可证收集或来源清单生成。
同 RID 的工作副本写入由进程锁串行保护，未变化的库不重写。

## 使用

所有平台需要 Python 3.10+、Bazelisk 和相应 C/C++ 工具链。Windows 使用 VS C++ 工具，
GAME 的 Windows ARM64 使用 ClangCL；Linux 使用系统编译器，Apple 平台使用 Xcode，Android 使用 NDK。
安装环境后，在 Rider 选择入口项目和设备，或运行普通命令：

```powershell
$env:AVALONIA_TELEMETRY_OPTOUT='1'
dotnet build OpenUtauMobile.Windows/OpenUtauMobile.Windows.csproj
dotnet build OpenUtauMobile.Android/OpenUtauMobile.Android.csproj -r android-x64
```

跨架构时只在最上层选择一次 RID；未选择时 Android 使用 SDK 的默认集合，桌面使用入口 OS 与当前架构。
配置 SDK/JDK 的安装环境或 IDE 设置即可，不需要重复传递原生库专用路径和编译参数。

已有上游测试保留为手动操作。先生成对应 `.inputs`，再运行：

```powershell
python native/build.py artifacts/native/win-x64/worldline.inputs --test
python native/build.py artifacts/native/win-x64/game.inputs --test
```

GAME 默认选择无需外部模型和参考数据的既有测试。维护依赖时使用同一入口的 `--update-lock`，
审查并提交对应库目录的 `MODULE.bazel.lock`。
