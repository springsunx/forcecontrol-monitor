# Win7 Modbus RTU 独立采集

采集器通过串口读取设备寄存器，提供认证 HTTPS 接口给仓库中的看板。设备读取使用 Modbus 功能码 03 或 04。程序支持查看映射配置和单次读数。

## 构建和启动

在仓库根目录运行以下命令。Win7 使用 32 位的 .NET Framework 采集器和 SQLite DLL。

~~~powershell
New-Item -ItemType Directory -Force direct/bin | Out-Null
./direct/build-win7.ps1
~~~

1. 下载 [SQLite 的 Windows x86 DLL](https://www.sqlite.org/download.html)，把 `sqlite3.dll` 放在 `SerialCollector.exe` 旁。
2. 将 `win7.example.json` 复制到程序目录并命名为 `serial.json`。填写真实的 Win7 地址、串口、站号和仪表点位。`Points` 里的 `Address` 使用报文中的零基地址，每个点可设置功能码、格式、字节序、比例和偏移。根据 RS-485 转换器的要求配置 `RtsEnable` 和 `DtrEnable`。
3. 在同一目录生成一个含 64 个十六进制字符的 `source-token.txt`。HTTPS 证书和 URL 权限可参考 [`main` 分支的 HTTP.sys 配置步骤](https://github.com/springsunx/forcecontrol-monitor/tree/main#win7-采集端)。绑定时使用本实例 `BindAddress` 和 `Port` 指定的地址和端口，并为 Docker 主机放行对应端口。
4. 执行 `SerialCollector.exe --check serial.json` 校验配置。确认现场串口由单个主站访问后，用 `SerialCollector.exe --probe serial.json` 核对各点位，再执行 `SerialCollector.exe serial.json` 启动采集。
5. 使用 [`compose.win7-direct.yaml`](../compose.win7-direct.yaml) 部署看板。配置 `SOURCE_HOST`、`SOURCE_PORT`、`WEB_BIND`，并在 Docker 主机上放置匹配的令牌和 CA 公钥证书。看板默认发布端口为 `8790`。

## 实时和历史

- `/api/v1/live` 返回内存中的最新成功采样及其时间。`PollMs` 控制读串口的间隔，默认一秒。
- 每个已完成且收到样本的分钟在 `minute_samples` 保留一行。字段达到 `MinimumSecondsPerMinute` 才生成均值。已存在的秒级 `samples` 可继续参与历史查询。
- `/api/v1/history` 返回当小时的已完成分钟以及最近 12 个完整小时。每小时至少需要 `MinimumMinutesPerHour` 个有效分钟。已配置的标干浓度会传给看板绘制曲线。
- 小时排放量 `nmhcEmissionKg` 将同一分钟的非甲烷总烃标干浓度（mg/m³）与烟气标况流量（Nm³/h）相乘并除以 60,000,000，再对整小时内两个值都有效的分钟累加。有效分钟低于 `MinimumMinutesPerHour` 时返回空值。
- 可将已知的排放速率映射到 `nmhcEmissionRate`，或设置 `EmissionRateFromStandardFlow`。后者用非甲烷总烃标干浓度（mg/m³）乘烟气标况流量（Nm³/h），除以 1,000,000 得到 kg/h。字段缺失时数据库使用空值。
- 把采集器切回原串口程序前，先停止采集器并释放串口与 HTTPS 端口。数据库和原工程可各自保留。

## 一体版看板

在 `serial.json` 启用 `"DashboardEnabled": true`，用 `BindAddress` 和 `Port` 指定网页地址，默认推荐局域网端口 8786。网页文件嵌入采集程序。浏览器直接读取实时数据和本地 SQLite 历史。报警阈值和显示因子分别由 `serial.json` 内的 `Alarm` 和 `Dashboard` 配置。首次启动会迁入旧 `alarm-settings.json` 中的有效阈值。

使用一键安装包时，采集程序注册为 Windows 服务，登录后可从托盘查看状态和管理服务。安装和构建命令见[一体版安装指南](installer/README.md)。

在可信局域网可用 `"UseHttps": false`，网页无需采集令牌。若沿用已有的 HTTPS 采集地址，保留原证书、端口和源令牌即可同时向 Docker 提供原有认证接口。Windows 防火墙按实际浏览器来源放行网页端口。
