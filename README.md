# Server Dashboard 服务器监控与运维面板

一个面向 Windows Server 与 Ubuntu Server 的轻量级 Web 管理面板。后端使用 C# / ASP.NET Core（.NET 8），前端为无外部依赖的原生 HTML / CSS / JavaScript，采用硬朗的 Windows 8 / Windows 10 Metro 磁贴风格：纯色块、方角控件、无渐变、无阴影、无模糊效果；顶栏与左侧导航统一使用 `#0070C0` 蓝色，当前导航项使用 `#00B0F0` 高亮。

发布产物为**单一自包含可执行文件**（Windows / Linux 各一个），并附带启动脚本与系统服务安装脚本。运行时不需要安装 .NET，不需要数据库，也不需要 Node.js 或任何前端 CDN。

## 1. 功能概览

- **主页**
  - 顶部展示 `Notification` 运维通知；未配置则不显示。
  - 历史折线图支持切换 10 分钟、1 小时、1 天、3 天、1 周范围；左侧显示纵轴刻度，鼠标滑过时浮窗显示时间与各系列数值。
  - CPU 型号、物理核心数、逻辑线程数、基准频率；实时占用率圆环、当前温度与历史折线图。
  - 内存总容量、已用/可用容量、交换空间；实时占用率圆环与历史折线图。
  - 每个 GPU 一个独立面板：型号、显存、驱动、总线位置、温度；GPU 利用率与显存占用率双圆环，以及历史折线图。
  - 网络实时接收/发送速率、窗口峰值与双线历史折线图。
  - 独立的温度历史面板：CPU 与各 GPU 温度曲线，并显示当前温度。
- **磁盘管理**
  - 列出 Windows 驱动器或 Linux 挂载点，展示卷标、文件系统、型号、设备名、容量与使用率。
  - 点击任一已挂载卷，弹出详情窗口：挂载点/盘符、设备节点、物理设备、型号、文件系统、容量、序列号、固件、健康状态、温度、通电时长、磨损度，以及可用的 SMART 属性表。
  - Linux 下额外列出已连接但未挂载的块设备，支持“挂载”到 `/mnt/{设备节点}`，以及“高级”自定义 `/mnt/` 下的挂载点；管理员模式下“高级”可直接输入任意绝对路径，目录不存在时自动创建。
  - Linux 磁盘枚举异步执行：`lsblk` 最长等待 3 秒、`df` 最长等待 2 秒；快照缓存 10 秒，轮询优先返回旧快照并由后台刷新，手动“刷新”会强制重扫。
  - 每个卷最近一次成功枚举的容量会单独缓存；本次 `df`/枚举失败或返回 0 时沿用上次成功值，避免进度条空白。
  - 管理员模式下，Linux 已挂载卷可执行 `umount`（`/`、`/boot` 等关键挂载点会被拒绝）。
  - 管理员模式下可为每个已挂载卷打开“占用分析”，按目录/文件列出大小、文件数，并支持逐级进入；根目录每小时后台异步扫描并缓存。
- **文件管理（管理员）**
  - 从根目录逐级浏览文件，显示大小、修改时间、所有者、所有组和权限模式。
  - 支持下载文件、上传（可批量）与同名替换、创建目录、删除文件/目录；Linux 支持修改所有者/组和权限，并可选择递归应用到子目录/文件。
  - 支持多选文件/目录后复制、移动、打包为 zip/tar/tar.gz；支持解包 zip/tar/tar.gz/tgz。
  - 复制、移动、上传、打包和解包进入后台任务队列；每个操作先写临时文件/目录，成功后再提交，失败或取消时尽力回滚。
  - 上传上限由 `FileUploadSizeLimitGB` 控制（浮点 GB；0 或负数表示不限）；采用临时文件写入后再移动，避免留下半截文件。
- **进程管理（管理员）**
  - 列出进程名、PID/父 PID、可执行路径、命令行、用户、CPU、内存。
  - 支持列表/进程树切换、文本过滤、多选批量结束进程。
  - 默认 25 秒刷新，可切换 5 秒或暂停。
- **网络连接（管理员）**
  - 列出 TCP/UDP 连接、监听端口、协议、方向、进程、本地/目标地址和状态。
  - 默认 25 秒刷新，可切换 5 秒或暂停。
- **文件监控**
  - 统计指定文件中包含关键字的行数；支持文本匹配和 `*`/`?` 通配符。
  - 管理员可新增/删除监控对象；配置持久化到 `Data/file-monitors.json`，详情显示命中行。
- **设备管理**
  - 列出 Windows PnP 设备或 Linux sysfs 设备名称、类别、总线路径和状态；缓存 1 小时，可手动刷新。
  - 支持列表/树状两种视图，树状视图按设备父子关系展开；支持按名称、类别、总线路径过滤。
  - Linux 优先使用 `lspci`、`lsusb` 和 sysfs 产品信息生成可读名称；Windows 使用 PnP 描述和 `pnputil` 父级关系。
  - `lspci` 名称只应用到 PCI 设备本身，USB/SCSI/block 子设备读取 `device/model` 等属性，避免磁盘被显示成 USB/SATA/阵列控制器。
- **用户管理（管理员）**
  - 用户视图列出本机用户、隶属组、用户目录、上次登录、sudo 状态；组视图列出全部用户组及成员。
  - 支持新增/编辑/删除用户：编辑时可修改登录名（Linux `usermod -l`、Windows `Rename-LocalUser`），支持密码与确认密码、附属组、Linux 用户目录、Linux sudo 权限；删除用户默认保留用户目录，可选择同时删除。
  - 支持新增/编辑/删除用户组：组名、组内成员；Linux 默认创建与用户名同名的组，Windows 默认加入 Users。
  - Linux 使用 `useradd`/`usermod`/`chpasswd`/`userdel`、`groupadd`/`groupmod`/`groupdel`、`chown`/`chmod`；Windows 使用 LocalAccounts PowerShell 模块。
- **移动端**
  - 窄屏使用左侧滑入式汉堡菜单，导航和管理员登录框与 PC 侧栏一致，不再挤占顶部。
- **管理员模式**
  - 左下角输入管理员密码进入；会话保存在 HttpOnly Cookie 中，默认 8 小时有效。
  - 可隐藏仅管理员可见的运维工具；重载工具、磁盘操作、用户管理、文件管理需要管理员会话。
  - 登录失败按 IP 限制为 5 次/分钟；同一 IP 在 15 分钟内累计失败 5 次后锁定 45 分钟。
- **网页终端（管理员）**
  - 左侧栏入口位于“运维工具”上方；通过 WebSocket 连接宿主 shell。
  - Windows 使用 `cmd`，Linux 使用 `/bin/bash`；命令以看板服务权限执行。
  - 终端输入行显示当前工作目录，`cd` 后自动更新；管理员会话失效后连接会被关闭；当前为行式终端，不提供完整 TTY/交互式全屏程序。
- **运维工具**
  - Metro 动态磁贴网格展示 `MaintenanceTools` 中定义的工具。
  - 点击磁贴弹出参数窗口，执行预定义命令序列，并按 `ResultPromptType` 展示结果。
- **任务队列（管理员）**
  - 左侧栏入口位于“运维工具”下方。
  - 查看文件任务进度、取消任务、清理暂存目录、清除已完成任务或清空队列。
- **配置与数据**
  - 启动时读取 `Config.cfg`，运行期间每 5 分钟自动重载（端口除外）。
  - 历史采样与运行日志以 JSON 写入 `Data` 目录；文件监控定义保存到 `Data/file-monitors.json`；每周清理过期记录。
- **安全**
  - 启动时检查管理员 / root 权限。
  - 基于 IP 的每秒命令提交限流；每个工具可用 `TrafficControlOverride` 覆盖限流值。
  - 运维工具输入防注入检查；可对单个工具显式跳过。
  - 管理员密码以明文保存在程序目录 `AdminPass.txt`；启动时读取，文件不存在或为空时生成 8 位随机密码写入。

## 2. 目标环境与依赖

| 项目 | 要求 |
| --- | --- |
| 目标操作系统 | Windows Server 2022；Ubuntu 22.04 LTS / 24.04 LTS |
| 目标 CPU | Intel Xeon Gold 6240R、AMD EPYC 9654（代码不绑定具体型号，使用通用系统接口） |
| 构建环境 | .NET SDK 8.0（建议 8.0.400 或更高）；可访问 NuGet.org |
| 运行环境 | **无 .NET 运行时依赖**（自包含发布） |
| Linux 运行库 | glibc 2.31+（Ubuntu 22.04/24.04 均满足） |
| 磁盘管理依赖 | util-linux（提供 `lsblk`、`mount`，Ubuntu 默认安装） |
| 进程/网络依赖 | Windows PowerShell（系统自带）；Linux `ss`（iproute2，Ubuntu 默认安装） |
| 设备名称可选依赖 | Linux：`lspci`（pciutils）、`lsusb`（usbutils）；缺失时回退到 sysfs 信息 |
| 用户/文件管理依赖 | Linux：`useradd`/`usermod`/`chpasswd`/`gpasswd`（passwd/shadow）、`groupadd`（passwd）、`find`（findutils）、`lastlog`；Windows：PowerShell LocalAccounts 模块（系统自带） |
| SMART 可选依赖 | Linux：`smartmontools`（`smartctl`）；Windows：PowerShell Storage 模块（系统自带） |
| GPU 可选依赖 | NVIDIA 驱动自带的 `nvidia-smi`；Linux AMD 使用内核 amdgpu sysfs；`lspci`（pciutils）可选，用于完善 GPU 名称 |
| CPU 温度 | Linux 通过 hwmon/thermal zone；Windows 通过 ACPI/WMI 尽力读取，部分服务器/虚拟机不暴露该传感器 |
| 浏览器 | 支持 ES2020、CSS Grid 的现代浏览器（Edge / Chrome / Firefox） |
| 数据库 | 无 |

### 安装运行依赖

- **Windows**：自包含发布，无需安装 .NET 运行时。`StartDashboard.bat --install-deps` 会执行环境检查（本产物没有必须下载的运行库）。NVIDIA GPU 监控需要安装 NVIDIA 官方驱动。
- **Ubuntu**：

  ```bash
  sudo ./start-dashboard.sh --install-deps
  ```

  该命令会通过 apt（或 dnf/yum）安装 `util-linux`、`pciutils` 与 `smartmontools`，并提示 NVIDIA / AMD 驱动为可选项。程序本体仍为自包含单文件，不需要安装 .NET。

## 3. 快速开始

### 3.1 Windows

1. 解压 `Release/Windows` 到任意目录（建议 `C:\Program Files\ServerDashboard` 或独立数据盘）。
2. 双击 `StartDashboard.bat`，或在命令行运行：

   ```bat
   StartDashboard.bat
   ```

3. 浏览器打开 `http://<服务器IP>:5245/`（端口以 `Config.cfg` 为准）。
4. 如需开机自启，以管理员身份运行 `Install-Service.bat`。

### 3.2 Ubuntu

```bash
# 建议放在无空格路径
sudo mkdir -p /opt/server-dashboard
sudo cp -r Release/Linux/* /opt/server-dashboard/
cd /opt/server-dashboard

# 解压/复制后赋予执行权限
sudo chmod +x ServerDashboard start-dashboard.sh install-service.sh uninstall-service.sh

# 前台运行（可先做环境检查）
sudo ./start-dashboard.sh --check
sudo ./start-dashboard.sh
```

浏览器打开 `http://<服务器IP>:5245/`。

### 3.3 防火墙

- Windows：`Install-Service.bat` 会自动尝试添加入站 TCP 规则；也可手动：

  ```bat
  netsh advfirewall firewall add rule name="Server Dashboard" dir=in action=allow protocol=TCP localport=5245
  ```

- Ubuntu：

  ```bash
  sudo ufw allow 5245/tcp
  ```

## 4. 注册为系统服务

### 4.1 Windows

以管理员身份运行：

```bat
Install-Service.bat
```

脚本会：

- 创建（或更新）名为 `ServerDashboard` 的自动启动服务；
- 配置失败自动重启策略；
- 尝试添加防火墙入站规则；
- 启动服务并查询状态。

管理命令：

```bat
sc.exe query ServerDashboard
sc.exe stop ServerDashboard
sc.exe start ServerDashboard
```

卸载：

```bat
Uninstall-Service.bat
```

服务以 `LocalSystem` 身份运行，日志与数据位于程序目录的 `Data` 子目录。若程序放在 `C:\Program Files` 下，LocalSystem 具有写权限。

> 注意：Windows 服务启动时工作目录不是程序目录。程序已显式使用可执行文件所在目录定位 `Config.cfg`、`Icons` 与 `Data`。

### 4.2 Ubuntu（systemd）

```bash
cd /opt/server-dashboard
sudo ./install-service.sh
```

脚本写入 `/etc/systemd/system/server-dashboard.service`，以 root 身份运行（磁盘挂载需要 root），并执行 `systemctl enable --now`。

常用命令：

```bash
systemctl status server-dashboard
journalctl -u server-dashboard -f
systemctl restart server-dashboard
```

卸载：

```bash
sudo ./uninstall-service.sh
```

> 服务以 root 运行是 Linux 磁盘挂载功能的要求。若只做只读监控，可自行将 `User=root` 改为低权限用户，但挂载按钮将不可用。

## 5. 配置文件 `Config.cfg`

`Config.cfg` 位于可执行文件同目录，内容为 JSON（文件名沿用 `.cfg` 后缀）。程序启动时若文件不存在，会自动写入内置默认配置。

完整示例：

```json
{
    "Port": 5245,
    "Title": "运维看板",
    "Icon": "Icons/controlpanel.png",
    "FavIcon": "FavIcons/FavIcon.png",
    "Notification": "",
    "TrafficControl": 2,
    "FileUploadSizeLimitGB": 5.0,
    "MaintenanceTools": [
        {
            "Name": "Fail2Ban解封",
            "Icon": "Icons/lock.png",
            "IsAdminOnly": 0,
            "TrafficControlOverride": 0,
            "Widgets": [
                { "Type": "TextBlock", "Text": "请输入您的IP地址" },
                { "Type": "TextBox", "Text": "0.0.0.0", "ResultVar": "sUserIP" }
            ],
            "IsInjectionCheckBypassed": 0,
            "Commands": [ "fail2ban-client unban {sUserIP}" ],
            "ResultPromptType": "IsSuccess"
        }
    ]
}
```

### 5.1 字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `Port` | int | 监听端口，1–65535。仅在启动时生效；运行中修改并重载会被忽略，需重启。 |
| `Title` | string | 网页顶部与浏览器标题栏标题。为空时回退为“运维看板”。 |
| `Icon` | string | 页面品牌图标路径，默认 `Icons/controlpanel.png`。为空时回退到该默认路径；文件不存在或无法解析时也使用内置 `controlpanel.png`。 |
| `FavIcon` | string | 浏览器标题栏/选项卡 FavIcon 路径，例如 `FavIcons/FavIcon.png`；该默认文件已内嵌。为空时回退到 `Icon`。 |
| `Notification` | string | 主页顶部运维通知。为空或未定义时不显示。 |
| `TrafficControl` | int | 单个 IP 每秒最多可提交的命令数量；`<= 0` 表示不限制。 |
| `FileUploadSizeLimitGB` | double | 文件管理单文件上传上限，单位 GB；`0` 或负数表示不限。热重载后对新上传生效。 |
| `MaintenanceTools` | array | 运维工具数组，见下。 |

#### 管理员密码文件

- 管理员密码不再写入 `Config.cfg`，而是使用程序目录下的 `AdminPass.txt`，文件内容为**明文密码**。
- 启动时若 `AdminPass.txt` 存在且非空，会读取其中的密码；不存在、为空或无法读取时，生成新的 8 位随机密码并写入该文件。
- 若程序目录不可写，会回退写入 `Data/AdminPass.txt`；启动日志会记录实际使用的路径。
- 修改密码：直接编辑 `AdminPass.txt` 并重启程序；运行中的进程只在启动阶段读取一次。
- 旧版本的 `DefaultPass.txt` 和 `AdminPasswordMD5` 配置项已不再使用；如需保留原密码，请把旧 `DefaultPass.txt` 的内容复制到 `AdminPass.txt`，并删除旧文件和配置字段。
- 该文件是敏感文件，请限制读写权限（Linux 会自动尝试设为 `600`），不要提交到代码仓库或备份到公开位置。管理员的“进入/退出”在浏览器左下角操作。

### 5.2 运维工具

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `Name` | string | 磁贴与弹窗标题。 |
| `Icon` | string | 磁贴图标路径。 |
| `IsAdminOnly` | bool/int | `1`、`true` 表示仅在管理员模式下出现在工具列表中，服务端也会拒绝非管理员执行。 |
| `TrafficControlOverride` | int | 大于 0 时，该工具使用此值作为每秒限流上限，并按工具独立计数；为 0 时使用全局 `TrafficControl`。 |
| `Widgets` | array | 弹窗控件，从上到下排列；底部固定为“取消 / 确定”。 |
| `IsInjectionCheckBypassed` | bool/int | `1`、`true` 表示跳过输入注入检查。默认 `0`。 |
| `Commands` | string[] | 点击“确定”后依次执行的服务器命令；失败即停止后续命令。 |
| `ResultPromptType` | string | `IsSuccess`：仅提示成功/失败；`RawResult`：展示原始输出；`None`：不弹窗。 |

`Widgets` 元素：

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `Type` | string | `TextBlock`（说明文本）或 `TextBox`（输入框）。 |
| `Text` | string | `TextBlock` 的显示内容；`TextBox` 的默认值。 |
| `ResultVar` | string | 仅 `TextBox` 使用，作为命令占位符变量名。 |

命令中的 `{变量名}` 会被对应 `TextBox` 的值替换。例如 `sUserIP` 为 `1.2.3.4` 时：

```text
fail2ban-client unban {sUserIP}
```

替换为：

```text
fail2ban-client unban 1.2.3.4
```

### 5.3 自定义图标

- 默认配置引用 `Icons/controlpanel.png`、`Icons/lock.png` 等参考图标；这些图标及默认 `FavIcons/FavIcon.png` 都已内嵌在可执行文件中，因此单文件发布、没有 `FavIcons` 目录时也能正常显示。
- `Icon` 用于页面品牌图标；`FavIcon` 专用于浏览器标题栏/选项卡。二者相互独立，`FavIcon` 为空时才回退到 `Icon`。
- 若希望使用自己的图标，在可执行文件同目录创建 `Icons` 或 `FavIcons` 文件夹，放入 PNG/JPG/GIF/WebP/ICO 文件，并在 `Config.cfg` 中填写相对路径（例如 `Icons/MyIcon.png`、`FavIcons/MyFavIcon.png`）。
- 发布包**不会**自动附带 `FavIcons` 目录；默认 FavIcon 已内嵌，自定义时再手动创建该目录即可。
- 磁盘上的同名文件优先于内嵌图标；`Icon` 为空时回退到 `Icons/controlpanel.png`，指定文件不存在或无法解析时也最后回退到内嵌 `controlpanel.png`。
- 图标接口只允许访问 `Icons` 与 `FavIcons` 目录，禁止 `..` 路径穿越和符号链接。

### 5.4 重载行为

- 默认每 **300 秒**重新读取一次 `Config.cfg`。
- 内容未变化时不会递增配置版本，也不会触发前端刷新。
- 解析失败时记录错误日志并继续使用上一份有效配置。
- `Port` 变更需重启程序。
- 测试时可使用环境变量临时缩短间隔（2–3600 秒）：

  ```bash
  SERVERDASHBOARD_CONFIG_RELOAD_SECONDS=3 ./ServerDashboard
  ```

  该变量主要供开发/验证使用，生产环境建议保持默认 300 秒。

### 5.5 默认管理员工具（Linux）

默认配置中的管理员专用工具使用以下命令：

| 工具 | 命令 |
| --- | --- |
| 重置Xorg | `pkill -u {sUserName} Xorg` |
| 重置Xorg和Xrdp | 先 `pkill -x Xorg || true`，再 `systemctl restart xrdp` |
| 重启 | `systemctl reboot` |
| 关机 | `poweroff` |

这些工具默认 `IsAdminOnly=1`，需要先在左下角进入管理员模式；请确认服务器上确实使用 Xorg/Xrdp 后再执行。

## 6. 安全说明

1. **权限检查**
   - Windows：检测当前进程是否属于 Administrators 组。
   - Linux：检测 `geteuid()` 是否为 0。
   - 权限不足时程序仍可启动以提供监控，但主页会显示权限提示，Linux 挂载接口会拒绝执行。

2. **流量控制**
   - `TrafficControl` 使用滑动 1 秒窗口，按客户端 IP 限制工具执行、挂载与卸载请求。
   - 工具配置 `TrafficControlOverride > 0` 时，该工具使用自己的上限并从独立计数桶限流。
   - 超限返回 HTTP 429，并带 `Retry-After: 1`。

3. **防注入**
   - 未跳过检查时，所有 `TextBox` 值会拒绝控制字符、换行及常见 Shell 元字符：
     `; & | $ \` < > " ' ( ) { } [ ] * ? ! ~ # % ^ \` 等。
   - 服务端校验为准，前端不做安全假设。
   - 命令通过 `cmd.exe`（Windows）或 `/bin/sh`（Linux）执行。`IsInjectionCheckBypassed=1` 会绕过检查，请只在完全可信的输入场景使用。

4. **访问控制**
   - 提供轻量级管理员模式：密码以明文保存在 `AdminPass.txt`；文件不存在时，启动阶段生成 8 位随机密码并写入。
   - 管理员会话是服务端随机 Token + HttpOnly/SameSite=Strict Cookie，默认 8 小时有效；登录失败按 IP 限制为 5 次/分钟；同一 IP 在 15 分钟内累计失败 5 次后锁定 45 分钟。
  - 用户管理、文件管理、进程管理、网络连接、占用分析等接口均在服务端校验管理员会话，非管理员直接请求返回 403。
  - 用户密码不会出现在命令行参数中：Linux 使用 `chpasswd` 标准输入，Windows 使用 PowerShell 标准输入；用户名、组名、路径和权限模式在服务端校验。
  - 文件管理允许管理员浏览、下载和删除非关键路径，风险很高；删除目录会递归删除内容。用户删除默认保留用户目录，可通过复选框选择同时删除；系统关键用户/组/路径会被拒绝。
  - 上传单文件上限由 `FileUploadSizeLimitGB` 控制，先写临时文件再替换；请只在受控内网使用。
  - 文件任务在**入队时**完成管理员校验，执行期间不再依赖 Cookie 会话；管理员中途退出或会话过期不会中止已开始的任务。任务队列接口本身仍需管理员会话。
  - 网页终端握手要求管理员会话，并每 20 秒复查一次管理员状态；会话失效会终止终端进程并关闭 WebSocket。终端拥有看板服务权限，风险极高。
   - `IsAdminOnly` 工具在非管理员模式下不会返回给前端；即使直接调用执行接口也会返回 403。
   - Linux 磁盘卸载要求管理员会话且进程为 root。
   - 管理员模式下的 Linux“高级挂载”允许输入任意绝对路径；服务端会拒绝 `/`、`/boot`、`/proc`、`/sys`、`/dev` 等关键路径，普通模式仍限制在 `/mnt/` 下。
   - 这不是完整的用户/权限系统，也没有 HTTPS 终结；请将面板部署在受控内网、VPN 或在前面加带认证的反向代理。`AdminPass.txt` 为明文密码文件，必须限制文件权限。
   - 运维工具可以执行配置文件中的任意命令；请严格控制 `Config.cfg` 的写权限。

5. **其他**
   - 图标接口只能读取程序目录 `Icons` 与 `FavIcons` 下的图片文件，禁止路径穿越与符号链接。
   - 请求体限制 32–64 KB；命令输出截断、命令超时（单条 60 秒、总计 3 分钟）。
   - 页面启用 CSP、`X-Frame-Options: DENY`、`nosniff` 等响应头。
   - 服务以 root / LocalSystem 运行，这是挂载与系统命令执行所需；请相应收紧服务器访问。

## 7. 数据与日志

程序目录（或回退的系统数据目录）下自动创建：

```text
Data/
  History/
    2026-11-30.json      # { "Samples": [ ... ] }，每 30 秒追加
  Logs/
    2026-11-30.json      # { "Entries": [ ... ] }，运行与错误日志
```

- 历史文件记录 CPU/内存占用率、CPU 温度、网络速率与各 GPU 的利用率/显存占用率/温度。
- 内存中保留最近 10 分钟（300 个采样点，2 秒一次）用于 10 分钟图表，启动时会从历史文件预填最近数据；1 小时至 1 周范围从按日 JSON 历史文件读取并按时间桶降采样，最多约 360 个点。
- 日志每 3 秒批量落盘；Error 级别立即落盘。
- 文件监控定义保存到 `Data/file-monitors.json`，监控结果仅缓存在内存中。
- 上传暂存文件写入 `Data/task-staging`，任务完成、失败或取消后清理；任务队列本身为内存态。
- 启动时及此后每 7 天清理一次超过 30 天的历史/日志文件。
- 若程序目录不可写，Windows 回退到 `%ProgramData%\ServerDashboard\Data`，Linux 回退到 `/var/lib/server-dashboard`；仍不可写时使用临时目录。启动日志会打印实际数据目录。
- 不依赖数据库。

## 8. 构建

### 8.1 一键构建

Windows（PowerShell 5.1+）：

```powershell
cd ServerDashboard
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Linux：

```bash
cd ServerDashboard
./build.sh
```

构建脚本会发布 `win-x64` 与 `linux-x64` 两个自包含单文件版本，并把 `Config.cfg`、README 与部署脚本复制到：

```text
Release/
  Windows/
    ServerDashboard.exe
    Config.cfg
    README.md
    StartDashboard.bat
    Check-Environment.bat
    Install-Service.bat
    Uninstall-Service.bat
  Linux/
    ServerDashboard
    Config.cfg
    README.md
    start-dashboard.sh
    install-service.sh
    uninstall-service.sh
  BUILD-INFO.txt
```

### 8.2 手动发布

```bash
dotnet publish ServerDashboard/ServerDashboard.csproj \
  -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:PublishTrimmed=true -p:TrimMode=partial \
  -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -o Release/Linux
```

Windows 将 `-r linux-x64` 换成 `-r win-x64`，输出目录换成 `Release/Windows`。

### 8.3 构建说明

- 目标框架：`net8.0`，ASP.NET Core Minimal API。
- 第三方 NuGet 包：`Microsoft.Extensions.Hosting.WindowsServices`（Windows 服务宿主）与 `System.Management`（Windows ACPI 温度读取）。
- JSON 使用 `System.Text.Json` 源生成器，兼容裁剪发布。
- 前端资源、默认配置与参考图标均内嵌进可执行文件；Web 端不访问任何外部 CDN。
- Linux 交叉发布时首次会从 NuGet 下载 `linux-x64` 运行时包，之后可离线构建。
- 可执行文件约 20 MB 左右（随版本略有变化）。

## 9. 项目结构

```text
ServerDashboard/                    # 代码仓库根目录
  ServerDashboard/                  # .NET 项目
    Program.cs                      # 启动、Kestrel、中间件、DI
    AppPaths.cs                     # 程序/数据目录定位与回退
    Configuration/                  # Config.cfg 模型、校验、周期重载
    Metrics/                        # Windows/Linux CPU、内存、网络、GPU 采集
    Disks/                          # 磁盘枚举、Windows 型号读取、Linux 挂载
    Security/                       # 权限检查、限流、防注入
    Services/                       # 命令执行
    State/                          # 采样、内存历史、JSON 持久化、清理
    Web/                            # API、DTO、图标、内嵌 Web 资源
    WebAssets/                      # index.html / app.css / app.js
    Assets/Icons/                   # 内嵌参考图标
    Assets/FavIcons/                # 内嵌默认 FavIcon
    Resources/DefaultCfg.json       # 内置默认配置
  Deploy/
    Windows/                        # 启动、服务安装/卸载脚本
    Linux/                          # 启动、systemd 安装/卸载脚本
  build.ps1 / build.sh
  README.md
DefaultCfg.json                     # 默认配置参考
Icons/                              # 提供的图标集
Release/                            # 构建产物
```

## 10. HTTP API 摘要

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/overview` | 主机、CPU、内存、GPU、网络、配置摘要、管理员状态与历史曲线 |
| POST | `/api/admin/login` | 管理员登录，Body：`{"Password":"..."}`；成功写入 HttpOnly 会话 Cookie |
| POST | `/api/admin/logout` | 退出管理员模式并删除会话 Cookie |
| GET | `/api/history?range=10m\|1h\|1d\|3d\|1w` | 指定范围的历史曲线（含 CPU/GPU 温度） |
| GET | `/api/tools` | 运维工具列表（非管理员自动隐藏 `IsAdminOnly` 工具） |
| POST | `/api/tools/{index}/execute` | 执行指定工具，Body：`{"Variables":{"var":"value"}}` |
| GET | `/api/disks` | 已挂载卷与（Linux）未挂载设备；`?refresh=1` 强制重扫，否则优先使用缓存 |
| POST | `/api/disks/mount` | Linux 挂载，Body：`{"Device":"/dev/sda1","MountName":"data1"}`；管理员可将 `MountName` 设为任意绝对路径 |
| POST | `/api/disks/unmount` | Linux 卸载（要求管理员会话），Body：`{"Device":"/dev/sda1","MountPoint":"/mnt/data1"}` |
| POST | `/api/disks/detail` | 磁盘详情与 SMART，Body：`{"Device":"C:","MountPoint":"C:\\"}` |
| GET | `/api/disks/usage?path=C:\\` | 目录占用分析（管理员）；首次返回 scanning，前端轮询 |
| GET | `/api/processes` | 进程列表（管理员）；`?refresh=1` 强制刷新 |
| POST | `/api/processes/kill` | 批量结束进程（管理员），Body：`{"Pids":[123,456]}` |
| GET | `/api/network` | TCP/UDP 连接列表（管理员）；`?refresh=1` 强制刷新 |
| GET | `/api/filemonitors` | 文件监控摘要与命中数；`?refresh=1` 强制扫描 |
| POST | `/api/filemonitors` | 新增文件监控（管理员），Body：`{"Path":"...","Keyword":"error","Wildcard":false}` |
| DELETE | `/api/filemonitors/{id}` | 删除文件监控（管理员） |
| GET | `/api/filemonitors/{id}` | 命中行详情 |
| GET | `/api/devices` | 设备清单；`?refresh=1` 强制刷新 |
| GET | `/api/users` | 本机用户与用户组列表（管理员） |
| POST | `/api/users` | 新增用户（管理员） |
| PUT | `/api/users/{name}` | 修改用户信息/密码/附属组（管理员） |
| DELETE | `/api/users/{name}` | 删除用户并保留用户目录（管理员） |
| POST | `/api/groups` | 新增用户组（管理员） |
| PUT | `/api/groups/{name}` | 修改组名和成员（管理员） |
| DELETE | `/api/groups/{name}` | 删除用户组（管理员） |
| GET | `/api/files?path=C:\\` | 目录列表与所有者/权限（管理员） |
| GET | `/api/files/download?path=C:\\...` | 下载文件（管理员，流式响应） |
| POST | `/api/files/mkdir` | 创建目录（管理员），Body：`{"ParentPath":"...","Name":"newdir"}` |
| POST | `/api/files/copy` | 后台复制任务（管理员），Body：`{"Paths":["..."],"DestinationPath":"...","Overwrite":false}` |
| POST | `/api/files/move` | 后台移动任务（管理员），Body同上 |
| POST | `/api/files/archive` | 后台打包任务（管理员），Body含 `ArchiveName`、`Format`（zip/tar/tar.gz） |
| POST | `/api/files/extract` | 后台解包任务（管理员），Body：`{"Path":"...","DestinationPath":"...","Overwrite":false}` |
| GET | `/api/tasks` | 当前任务队列（管理员） |
| POST | `/api/tasks/{id}/cancel` | 取消任务（管理员） |
| POST | `/api/tasks/clear?mode=completed\|all` | 清除已完成或清空队列（管理员） |
| POST | `/api/tasks/cleanup-staging` | 清理已结束/无关联任务的 `task-staging` 暂存目录（管理员） |
| WS | `/ws/terminal` | 管理员网页终端 WebSocket；握手和管理员状态均校验会话 |
| POST | `/api/files/upload` | multipart 批量上传/替换文件（管理员，字段：`path`、`overwrite`、`file`） |
| POST | `/api/files/delete` | 删除文件或空目录（管理员），Body：`{"Path":"..."}` |
| POST | `/api/files/permissions` | Linux 修改所有者/组/权限（管理员） |
| GET | `/api/icon?path=Icons/lock.png` | 图标（限制在 Icons / FavIcons 目录或内嵌图标） |
| GET | `/api/health` | 健康检查 |

所有接口与页面同源，无跨域配置。工具执行接口会应用 `TrafficControl` 或工具的 `TrafficControlOverride` 限流；管理员接口使用独立 Cookie 会话。

## 11. 平台与 GPU 支持矩阵

| 平台 / GPU | 型号 | 显存 | 利用率 | 显存占用 | 温度 |
| --- | --- | --- | --- | --- | --- |
| Windows + NVIDIA（有 `nvidia-smi`） | ✅ | ✅ | ✅ | ✅ | ✅ |
| Linux + NVIDIA（有 `nvidia-smi`） | ✅ | ✅ | ✅ | ✅ | ✅ |
| Linux + AMD（amdgpu sysfs） | ✅（lspci 可选） | ✅ | ✅ | ✅ | ✅（hwmon） |
| Linux + Intel / 其他 | ✅（lspci 可选） | 部分 | ❌ 显示 — | 部分 | 部分（hwmon） |
| Windows + 非 NVIDIA | ✅（注册表） | ✅（若驱动提供） | ❌ 显示 — | ❌ 显示 — | ❌ 显示 — |
| 无 GPU / 虚拟机显示适配器 | 不显示 GPU 面板 | — | — | — | — |

- Windows 下会过滤 Microsoft Remote Display、Hyper-V Video、ToDesk、Parsec、ASPEED BMC 等虚拟/带外显示适配器。
- 无法获取的指标以 `—` 展示，不会伪造为 0。
- NVIDIA 依赖驱动自带的 `nvidia-smi`；未安装时 NVIDIA 面板可能仅显示注册表中的基础信息或不显示。

## 12. 验证与已知限制

已在以下环境完成构建与功能验证：

- Windows Server 2022 Datacenter（构建环境）；
- AMD EPYC 9654，384 逻辑处理器，512 GB 内存；
- 2 × NVIDIA GeForce RTX 3090（`nvidia-smi` 正常）；
- 8 个 Windows 卷（型号通过 `IOCTL_STORAGE_QUERY_PROPERTY` 正确读取）。

已验证：主页实时指标与图表、温度面板与范围切换、配置热重载、工具执行（`IsSuccess` / `RawResult` 路径）、注入拦截、429 限流、磁盘列表与磁盘详情/SMART 弹窗、图标回退、服务安装与启动（Windows）；进程列表/树/过滤/结束、网络连接、文件监控增删/命中详情、设备树/搜索、磁盘占用分析（Windows）；Windows 用户/组增删改与改名、文件管理批量上传/下载/复制/打包/解包/删除、任务队列与取消清理、网页终端命令交互、管理员 5 次失败锁定和移动端汉堡菜单与管理员登录。

已知限制：

- 本次构建环境为 Windows，Linux 版本已成功交叉编译并生成自包含单文件，但**未在真实 Ubuntu 主机上做运行验证**。首次部署建议执行 `./start-dashboard.sh --check`，再以 `--install-deps` 安装 util-linux、pciutils、usbutils 与 smartmontools。Linux 专用代码路径包括 `/proc`、`/sys`、`lsblk`、`lspci`、`lsusb`、`ss`、`lastlog`、`useradd`/`usermod`/`chpasswd`/`gpasswd`、`chown`/`chmod`、`smartctl`、`mount` 与 systemd 单元。
- 文件管理页面在 Windows 上不显示 Unix 所有者/权限模式（显示 `—`），也不支持 chown/chmod；根目录、系统关键目录和程序目录受到删除保护。
- 文件任务队列保存在内存中，程序重启后未完成任务不会恢复，`Data/task-staging` 中的残留暂存文件需要手动清理；复制/移动/打包/解包采用临时文件与尽力回滚，但系统崩溃等极端情况下仍可能留下临时项。
- 用户/文件管理是高危操作，当前只提供单一管理员密码门禁；没有细粒度角色、操作审计或 HTTPS。
- 设备可读名称在 Linux 上依赖 `lspci`/`lsusb` 与 sysfs 产品信息；缺少 pciutils/usbutils 时会退回为 PCI/USB ID，设备树仍可显示。
- 进程 CPU 百分比通过相邻两次采样差值计算，首次打开页面时可能显示 0 或较低值，刷新后稳定；进程/连接/设备列表均受系统权限与命令可用性影响。
- 文件监控按行读取文本文件，最多扫描 500,000 行并保留前 500 行命中详情；超过 50 MB 的文件会标记为可能截断，不适合作为二进制文件检查工具。
- 磁盘占用分析会对目录递归求和，根目录首次扫描可能持续较长时间；扫描在后台进行并缓存 1 小时，关键系统目录/伪文件系统会被跳过。
- CPU 温度依赖硬件与驱动暴露传感器：Linux 读取 hwmon/thermal zone；Windows 通过 ACPI/WMI 尽力读取，部分服务器、虚拟机或 Hyper-V 环境不提供该数据，此时页面显示 `—`，不会伪造数值。
- Windows 磁盘 SMART 使用 PowerShell Storage Reliability 计数器，通常提供健康状态、温度、磨损与序列号，但不提供完整 ATA/NVMe 属性表；需要完整属性表时可在 Windows 安装 smartmontools 后自行扩展。Linux 的 SMART 属性表依赖 smartmontools。
- Windows 非 NVIDIA GPU 的实时利用率与温度未接入 PDH/DXGI；仅展示注册表中的型号与显存。
- 管理员模式是单一密码门禁，没有用户、角色、审计或 HTTPS；不要直接暴露到公网。密码以明文保存在 `AdminPass.txt`，仅适合受控内网。
- 挂载/卸载操作直接调用系统 `mount`/`umount`，不修改 `/etc/fstab`，重启后不会自动挂载；卸载关键挂载点会被拒绝。
- 程序启动时无法自动提权；Linux 挂载、卸载与部分 SMART 读取需要 root 运行。
