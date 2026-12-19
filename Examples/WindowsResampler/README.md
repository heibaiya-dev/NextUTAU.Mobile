# Aurora Windows 重采样器

小型 UTAU 命令行示例。`bin/Aurora-x86.exe` 是 PE32 控制台程序，适合具备 32 位 Windows 支持的 Wine 或 WoW64 环境。`bin/Aurora-x64.exe` 是 PE32+，适用于 64 位环境。两者只调用 KERNEL32 的六个基础函数，无需安装 VC++ 运行库。源代码和编译结果按仓库根目录的 Apache-2.0 许可分发，再分发时请附上该许可。

安装带 MSVC x86/x64 工具和 Windows SDK 的 Visual Studio Build Tools 后，在移动端仓库根目录用 Windows 命令提示符运行以下命令。请为输出选择独立文件，已有同名输出会被覆盖。

```bat
Examples\WindowsResampler\build.cmd
Examples\WindowsResampler\bin\Aurora-x86.exe OpenUtauMobile\Assets\AuroraVowels\a.wav result.wav C4 100 "" 8 1800 90 110 100 0 !120 AA
```

输入和输出均为 44.1 kHz、单声道、16 位 PCM WAV。示例将元音重采样为 C4，回环补长至 1800 毫秒。支持音名、固定区速度、起始偏移、时长、固定区长度、正负截尾和音量。毫秒参数四舍五入，适合 30 秒内的稳定单音。通过波形周期估算基频，改变播放速率会同时移动共振峰。保留 UTAU 的标志、调制、速度标记与音高曲线参数位置，当前不解析这些扩展参数。

退出码 0 表示成功，1 表示参数不足，2 表示输入格式或读取失败，3 表示选区或时长无效，4 表示音名无效，5 和 6 分别表示创建和写入输出失败。
