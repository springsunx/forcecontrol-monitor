# ForceControl Monitor · 力控废气排放在线监控

Win7 采集端通过力控 DBCOM 接口只读访问实时和历史数据库。Docker 看板主动拉取数据，浏览器从看板读取。Win7 和看板主机分别只需开放一个端口。

现场直接连接 Modbus RTU 仪表时，可使用同仓库的 [Win7 独立采集端](https://github.com/springsunx/forcecontrol-monitor/tree/modbus-direct/direct)。

```text
浏览器 ── HTTP :8786 ──▶ Docker 看板 ── HTTPS :8787 ──▶ Win7 采集端 ── DBCOM ──▶ 力控 CEMS
```

- 实时显示三种污染物的测量值、标干值、折算值及六项烟气参数。
- 浓度趋势的时间轴固定在当前整小时。例如 `14:09` 时，横轴显示 `14:00–15:00`，截至当前的已完成分钟按分钟均值绘制。蓝色虚线表示本小时已有非甲烷总烃分钟均值的平均值。
- 最近 12 个已结束整小时显示非甲烷总烃的浓度均值和排放量（kg）。支持标干历史的采集端使用标干浓度。旧力控接口使用测量浓度，图表副标题会标注统计口径。手机先显示最新时段，向右滑动查看更早时段。
- 非甲烷总烃的实时测量值超过第一档时整屏标红并循环短响，超过第二档时切换为循环长响。默认阈值为 30 和 40 mg/m³，均按严格大于判断。页面的「阈值设置」会立即更新此看板的所有浏览器，设定保存在 Compose 的 `alarm_settings` 卷。报警声音默认开启。若浏览器限制自动播放，先点击页面或按键即可尝试激活声音。每个页面可单独「静音」和「恢复声音」。
- 连接中断时，看板显示橙色提示和最后收到数据的时间，双声提示每 4 秒重复一次。连接恢复时会停止断线提示音，并按实时读数恢复浓度报警判断。断线和浓度报警共用「静音」。
- Win7 启动时读取力控历史库，部署新的 Docker 看板时可以直接回填已有历史。

## Win7 采集端

1. 从仓库的 [Actions](https://github.com/springsunx/forcecontrol-monitor/actions) 进入成功的构建，下载 `forcecontrol-win7-x86`。也可以在有 .NET Framework 编译器的 Windows 上运行 `powershell -File windows/build.ps1`。
2. 将 `ForceControlAgent.exe` 放到 Win7 的独立目录。把现场已获授权的 DBCOM SDK 文件 `DbCommFC7.exe`、`DbCommOcx.ocx`、`AxInterop.DBCOMMOCXLibFC7.dll` 和 `Interop.DBCOMMOCXLibFC7.dll` 放在同一目录。目标环境为 Win7、.NET Framework 4.5.2 和力控 V7.2 的 32 位 DBCOM 接口。
3. 将 `agent.example.json` 复制成 `agent.json`，把 `BindAddress` 设为 Docker 主机能访问的 Win7 IPv4 地址。使用 `openssl rand -hex 32` 或等效工具生成 32 字节随机令牌，并保存为 `source-token.txt`。在 Docker 主机上放置相同的令牌文件，限制两个文件的读取权限。
4. 在 Win7 的本地计算机个人证书存储中安装 HTTPS 证书及其私钥。证书的 SAN 应包含 `BindAddress` 对应的 IP。将签发此证书的 CA 以 PEM 导出并放到 Docker 主机，命名为 `source-ca.pem`。
5. 管理员在 Win7 为 HTTP.sys 绑定证书和 URL。将 `WIN7_IP`、`CERT_THUMBPRINT`、`MACHINE\Account` 替换为实际值，并通过防火墙仅允许需要拉取的 Docker 主机访问 `8787`。[Microsoft HTTP.sys 配置文档](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/netsh-http)

   ```bat
   netsh http add sslcert ipport=WIN7_IP:8787 certhash=CERT_THUMBPRINT appid={0AE2AAC5-22C5-4A12-ADCE-478892FB0EA0} certstorename=MY
   netsh http add urlacl url=https://WIN7_IP:8787/ user=MACHINE\Account
   ```

6. 将 `Start-ForceControlAgent.ps1` 放到采集端目录，用正在运行力控的 Windows 账户执行 `powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File Start-ForceControlAgent.ps1`。启动脚本将输出和采集警告分别写入 `agent.stdout.log` 和 `agent.stderr.log`，并返回采集程序的退出码。单次采集超时由采集程序自动重试。
7. 在任务计划程序中设置为「仅当用户登录时运行」，添加该用户登录时的触发器，以及每隔 1 分钟无限期重复的定时触发器。在任务已运行时选择「不启动新实例」。Win7 重启后需登录采集账户，远程桌面断开时保留该会话。

采集端提供 `GET /api/v1/live` 和 `GET /api/v1/history`，需要 `Authorization: Bearer <token>`。实时和历史使用独立采集进程。Docker 连接 HTTPS 时验证证书和主机 IP。

## Docker 和 Dockge

将 `compose.yaml`、`.env.example`、`source-token.txt` 和 `source-ca.pem` 放在项目目录，把 `.env.example` 复制成 `.env`。

| 配置 | 用途 |
| --- | --- |
| `SOURCE_HOST` | Win7 采集端 IP |
| `WEB_BIND` | 看板在 Docker 主机上的绑定地址，默认 `127.0.0.1`。从局域网访问时填写 Docker 主机的局域网 IP |
| `SITE_NAME` | 网页标题上方显示的站点名称 |
| `DASHBOARD_IMAGE` | 可选，默认为 `ghcr.io/springsunx/forcecontrol-monitor:main`，也可填版本号或提交对应的镜像标签 |

Docker 镜像内的进程使用 UID 1000。在 Linux 上安排 Compose 文件绑定的令牌和 CA 对该 UID 可读。例如让令牌只归 UID 1000 可读，CA 公钥证书可设为 `0644`。通过 [GHCR 容器仓库文档](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry) 查看私有镜像登录方法。

```sh
docker compose pull
docker compose up -d
```

使用 Dockge 时，把项目文件放在 Dockge 的 stacks 目录下的 `forcecontrol-monitor` 文件夹中，再扫描项目目录。部署后访问 `http://看板主机IP:8786/`。镜像只发布网页端口 `8786`。

## 数据口径

- 北京时间（UTC+8）为时间基准。独立采集端用同一分钟的非甲烷总烃标干浓度（mg/m³）乘标况流量（Nm³/h），再除以 60,000,000 得到该分钟的排放量（kg），最后按整小时累加有效分钟。旧力控接口提供测量浓度和原生排放速率 `F_NOX_5A.PV`，小时排放量显示为横线。
- 此实现使用本项目的点位映射。原力控工程用 `DUST`、`SO2`、`NOX` 标签分别承载总烃、甲烷和非甲烷总烃。将它接到其他力控工程前，请先核对 `windows/ForceControlReader.cs` 中的点位、单位和 `NormalDataFlag`。
- 分钟均值使用采样时刻或此前最近 2 秒内的状态标记，状态正常的记录才参与计算。对于约 1 秒一条的原生历史，默认每分钟至少有 45 个有效秒才生成均值。每个指标在整小时内至少有 45 个有效分钟才显示小时均值，缺测显示为横线。[HJ 1286—2023](https://www.mee.gov.cn/ywgz/fgbz/bz/bzwb/jcffbz/202303/t20230314_1019450.shtml)

## 构建与验证

```sh
node --test tests/dashboard.test.js
docker build -t forcecontrol-monitor .
```

GitHub Actions 在提交 `main` 或推送 `v*` 标签时编译 Win7 x86 采集程序、测试看板，并在成功后将 Linux `amd64` 和 `arm64` 镜像发布到 GHCR。版本使用 Git 标签，构建同时提供 `sha-<提交前 12 位>` 镜像标签。
