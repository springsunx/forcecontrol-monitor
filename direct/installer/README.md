# Win7 采集与看板一体版

安装后，一台 Win7 同时读取仪表、保存 SQLite 历史并提供网页。电脑和手机在可访问的局域网内直接打开 Win7 地址。看板沿用实时浓度、整点分钟趋势、12 小时统计、排放量（kg）、两档浓度报警和断线提示。

## 安装

1. 确认系统为 Windows 7 SP1，串口驱动可用，系统已安装 .NET Framework 4.5.2 或更高版本。可从微软下载 [.NET Framework 4.8 离线安装包](https://dotnet.microsoft.com/zh-cn/download/dotnet-framework/net48)。
2. 双击 `Setup-CEMS-Win7-Integrated.exe` 并允许管理员提升。使用 ZIP 时先解压全部文件，再双击 `Install-CEMS.cmd`。
3. 如果有多块网卡，输入浏览器访问的 Win7 IPv4。确认仪表串口，直接回车使用 COM1。安装器会试读标干浓度及标况流量，并创建开机自动启动的 `CEMS-Integrated` 任务。
4. 在电脑或手机打开安装结果给出的地址，例如 `http://192.168.8.133:8786/`。

默认安装目录为 `C:\ProgramData\CEMS-Integrated`。分钟历史写入 `measurements.sqlite3`，网页报警阈值保存在 `alarm-settings.json`。使用同一个安装包复检时会沿用现有配置和数据。

## 仪表和局域网

包内的 `BOCON-RTU.json` 对应已核对的博控点表，Modbus RTU 从站 1，9600、8N1，功能码 04，ABCD 浮点。其他仪表应先核对点表、字节序、串口参数及流量单位。若旧采集程序已占用 COM1，先按现场切换流程释放串口。

网页只用 HTTP 8786，防火墙默认允许 `LocalSubnet`。若可信客户端在路由相连的其他子网，首次安装时可从解压目录在管理员 PowerShell 中运行：

~~~powershell
powershell -ExecutionPolicy Bypass -File .\Install-CEMS.ps1 -BindAddress 192.168.8.133 -SerialPort COM1 -RemoteScope "LocalSubnet,192.168.10.0/24"
~~~

## 已在用的采集端

原采集端和一体版共用 SQLite 数据格式。切换前对数据库做在线备份，或停采并完成备份，再将备份恢复到一体版的数据库路径。现有 HTTPS 采集端也可以原地启用内置看板，保留旧端口与凭据继续支持现有 Docker 看板。这个转换需核对现场任务和防火墙。

## 从源码构建

在装有 .NET Framework 编译器的 Windows 上运行以下命令。用下载的 SQLite Windows x86 DLL 路径替换示例中的 `sqlite3.dll`。

~~~powershell
.\direct\installer\build-package.ps1 -SQLiteDll .\sqlite3.dll -OutputDir .\out -RunTests
~~~

输出目录包含一键安装程序、ZIP 和 SHA-256 校验文件。
