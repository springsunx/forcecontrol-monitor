# ForceControl Monitor · Win7 废气采集与看板一体版

`win7-integrated` 分支在同一台 Windows 7 主机上读取 Modbus RTU 仪表、保存 SQLite 历史并提供网页看板。采集与网页由 `CEMS-Integrated` Windows 服务提供，系统启动后即可运行。电脑和手机通过局域网访问 Win7 主机，网页默认使用 HTTP 8786。

```text
Modbus RTU 仪表 ── RS-485 ──▶ Win7 一体版 ── HTTP :8786 ──▶ 电脑和手机
                               └── SQLite 历史
```

## 快速安装

1. 准备 Windows 7 SP1、.NET Framework 4.5.2 或更高版本，以及可用的串口驱动。安装包内的 `BOCON-RTU.json` 是博控仪表示例点表，其他仪表请先核对寄存器和串口参数。
2. 双击 `Setup-CEMS-Win7-Service.exe` 并允许管理员提升。使用 `Win7-CEMS-Service.zip` 时，先解压全部文件，再运行 `Install-CEMS.cmd`。从源码生成安装包的方法见下文。
3. 按提示确认 Win7 的局域网 IPv4 和采集串口。默认串口为 `COM1`。安装器会试读仪表并注册自动启动服务。
4. 在电脑或手机打开安装器给出的网页地址。登录安装账户后，通知区域的 CEMS 图标可打开看板、查看采集状态、修改采集配置和管理服务。

默认安装目录为 `C:\ProgramData\CEMS-Integrated`。`serial.json` 保存串口、仪表点位、看板显示和报警配置，`measurements.sqlite3` 保存历史数据。迁移已有服务时，先备份配置和数据库，再按安装指南切换。

[详细安装、配置和迁移指南](direct/installer/README.md)

## 看板功能

- **实时看板**显示污染物浓度和烟气参数，提供当前整小时的分钟趋势和最近 12 个完整小时的统计。配有两种浓度口径时，浏览器标签页可切换测量值与标干值，浓度趋势、小时排放量和报警读数随之切换。默认使用标干值。
- **历史趋势**支持近 24 小时、近 7 天、近 30 天，以及按有数据的日期自选范围。时间滑条可联动查看同一时段的浓度、排放量和烟气参数。
- **两档浓度报警和断线提醒**支持声音、静音和网页阈值设置。报警阈值写入 `serial.json`。小时排放量用每个有效分钟的浓度和标况流量换算为 kg 后累加。
- **在线查看人数**在两页共用。同一网址下，同一个浏览器的多个标签页计为一位。该浏览器停止前台访问约 45 秒后从计数中移除。

## 从源码构建

检出 `win7-integrated` 分支。在装有 .NET Framework 编译器的 Windows 上准备 `sqlite3.dll` 的 **Windows x86** 版本，再从仓库根目录执行。

```powershell
.\direct\installer\build-package.ps1 -SQLiteDll .\sqlite3.dll -OutputDir .\out -RunTests
```

`out` 目录会生成 `Setup-CEMS-Win7-Service.exe`、`Win7-CEMS-Service.zip` 和 `Win7-CEMS-Service-SHA256.txt`。

## 其他部署方式

- [Win7 Modbus RTU 独立采集](direct/README.md)提供认证 HTTPS 接口，适合采集与 Docker 看板分开部署。
- [力控 DBCOM 采集与 Docker 部署](https://github.com/springsunx/forcecontrol-monitor/tree/main)见 `main` 分支。
