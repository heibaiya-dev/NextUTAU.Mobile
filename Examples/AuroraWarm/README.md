# Aurora Warm

这是一个独立的 .NET 10 外部渲染器示例，适用于 Classic 声库。先由宿主的 Worldline-R 合成，
再将 60% 原声与 40% 的 1.8 kHz 一阶低通输出混合。音高、时长和表情图与 Worldline-R 相同，
高频更柔和。示例不需要额外模型、联网或设备权限，不会将效果写入原声缓存。

在已生成 Release 版 Core 的移动端仓库根目录执行：

```powershell
$env:AVALONIA_TELEMETRY_OPTOUT='1'
dotnet build Examples/AuroraWarm/AuroraWarm.csproj -c Release
```

如果 Core 位于其他目录，在命令末尾加 `-p:CoreAssembly="D:\path\OpenUtau.Core.dll"`，
指向与目标应用匹配的 .NET 10 程序集。示例不会重建 Core，也不会自动加入应用。

只需导入 `Examples/AuroraWarm/bin/Release/net10.0/AuroraWarm.dll`。按应用提示完成加载后，
在已分配 Classic 声库的轨道选择 **Aurora Warm**，播放同一乐句并切换回 **WORLDLINE-R** 对比。
不要导入 Core、调试符号或构建目录。外部 DLL 会执行代码，只安装来源可信的文件。
