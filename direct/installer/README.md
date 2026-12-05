# Win7 采集与看板一体版

安装后，一台 Win7 同时读取仪表、保存 SQLite 历史并提供网页。电脑和手机在可访问的局域网内直接打开 Win7 地址。看板沿用实时浓度、整点分钟趋势、12 小时统计、排放量（kg）、两档浓度报警和断线提示。

实时看板页头的「历史趋势」可以查看 24 小时、7 天、30 天，或自选起止日期。日历允许选择有有效分钟记录的日期，缺测时段会留空。长日期范围按日显示，日排放量为有效小时排放量之和。点选图表或移动时间条可对照同一时段的烟气参数。

两页的「在线查看」共用一个计数。同一网址下，同一浏览器打开多个标签页计为一位。该浏览器停止前台访问约 45 秒后从计数中移除。

## 安装

1. 确认系统为 Windows 7 SP1，串口驱动可用，系统已安装 .NET Framework 4.5.2 或更高版本。可从微软下载 [.NET Framework 4.8 离线安装包](https://dotnet.microsoft.com/zh-cn/download/dotnet-framework/net48)。
2. 双击 `Setup-CEMS-Win7-Service.exe` 并允许管理员提升。使用 ZIP 时先解压全部文件，再双击 `Install-CEMS.cmd`。
3. 如果有多块网卡，输入浏览器访问的 Win7 IPv4。确认仪表串口，直接回车使用 COM1。安装器会按仪表配置试读实时点位，并注册自动启动的 `CEMS-Integrated` Windows 服务。
4. 在电脑或手机打开安装结果给出的地址，例如 `http://192.0.2.10:8786/`。

默认安装目录为 `C:\ProgramData\CEMS-Integrated`。分钟历史写入 `measurements.sqlite3`，采集、网页和报警配置统一保存在 `serial.json`。使用同一个安装包复检时会沿用现有配置和数据。

安装用户登录后，同一个 `SerialCollector.exe` 会以托盘模式运行。绿色表示采集正常，橙色表示部分点位缺失，红色表示采集停滞或 Windows 服务已停止。右键可打开看板、修改配置、启动服务、停止服务或重启服务。更改运行中服务的配置后会重启采集并验证读数，验证失败会尝试恢复原配置。退出托盘只会关闭图标。

后台采集和网页由 Windows 服务提供，用户注销后仍可访问。也可以打开 `services.msc`，找到 `CEMS-Integrated` 管理服务。

## 仪表和局域网

包内的 `BOCON-RTU.json` 对应已核对的博控点表，Modbus RTU 从站 1，9600、8N1，功能码 04，ABCD 浮点。其他仪表应先核对点表、字节序、串口参数及流量单位。若旧采集程序已占用 COM1，先按现场切换流程释放串口。

## 在 serial.json 中配置因子

- `Points` 为各点位定义寄存器地址、功能码、数据格式、字节序和倍率。点位 ID 区分大小写。新增的点位会写入同一个 SQLite 文件。
- `Dashboard.Pollutants` 设置污染物行的 `Name`、`Unit`、`Decimals`，以及对应的 `Measured`、`Standard` 和 `Converted` 点位 ID。缺少的列可省略。 `Dashboard.Parameters` 用 `Field`、`Name`、`Unit` 和 `Decimals` 配置烟气参数。
- `Dashboard.MinuteTrend` 指定同单位的分钟趋势点位，`AverageField` 指定分钟趋势中的平均值线，`HourlyField` 指定 12 小时曲线。设置 `EmissionFlow` 时，小时排放量按配置的浓度（mg/m³）和标况流量（Nm³/h）计算。
- 浓度口径由当前浏览器标签页记忆，新打开的页面默认使用标干值。切换时，对配有两种口径的污染物同时更新高亮列、趋势、小时浓度、小时排放量和报警读取点，沿用站点的两档阈值。两种小时排放量各自用对应的分钟浓度和配置的 `EmissionFlow` 计算。每种口径均需满足有效分钟数要求。
- `Alarm` 用 `Enabled`、`Field`、`Short`、`Long` 配置超限报警。网页保存阈值后，立即更新 `serial.json` 的 `Alarm`。手动改动点表或显示配置后，可从托盘重启服务。

网页默认使用 HTTP 8786，防火墙默认允许 `LocalSubnet`。若可信客户端在路由相连的其他子网，首次安装时可从解压目录在管理员 PowerShell 中运行以下命令。请将示例地址替换为现场地址。

~~~powershell
powershell -ExecutionPolicy Bypass -File .\Install-CEMS.ps1 -BindAddress 192.0.2.10 -SerialPort COM1 -RemoteScope "LocalSubnet,198.51.100.0/24"
~~~

通过反向代理提供看板时，可在 `serial.json` 顶层配置 `"DashboardAllowedOrigins": ["https://cems.example.com"]`，然后重启服务。这允许从列出的 HTTPS 地址保存报警阈值。填写浏览器使用的协议、域名和非默认端口，省略路径。反代应转发浏览器发送的 `Origin`（保存阈值）和 `X-CEMS-Viewer`（在线人数）请求头，并由反代管理外部访问权限。

## 已在用的采集端

原采集端和一体版共用 SQLite 数据。切换前对数据库做在线备份，或停采并完成备份，再将备份恢复到一体版的数据库路径。旧版升级时，首次启动会将旧 `alarm-settings.json` 的有效阈值迁入 `serial.json`，并补齐原有看板的显示配置。确认迁移后可归档旧的报警文件。已有 `serial.json` 报警设置优先。

现有 HTTPS 采集端也可以原地启用内置看板，保留旧端口与凭据继续支持现有 Docker 看板。这个转换需核对现场任务和防火墙。

从任务计划版切换时，先确认旧实例已备份并释放串口和网页端口，再迁移数据库和站点配置。安装器会检查旧的同名采集任务和已存在的二进制文件，避免两个实例同时占用串口。

## 从源码构建

在装有 .NET Framework 编译器的 Windows 上运行以下命令。用下载的 SQLite Windows x86 DLL 路径替换示例中的 `sqlite3.dll`。

~~~powershell
.\direct\installer\build-package.ps1 -SQLiteDll .\sqlite3.dll -OutputDir .\out -RunTests
~~~

输出目录包含一键安装程序、ZIP 和 SHA-256 校验文件。
