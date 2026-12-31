# GitHub 直连加速器（单文件 exe，v1.0.0）

一个高效、简洁、稳定的 GitHub 直连小工具：**自动找出每个 GitHub 域名当前最快的可用 IP 并写入 hosts**，同时修复本机系统 DNS 异常。单文件约 85 KB，双击即用，无需安装任何运行库（Windows 10 / 11 自带 .NET Framework 4.x）。

## 它做了什么

| 功能 | 说明 |
| --- | --- |
| 智能选速 | 并发向阿里 / 腾讯 / 114 等公共 DNS 查询 13 个 GitHub 关键域名（github.com、api.github.com、codeload.github.com、raw/objects/release-assets/media/camo/avatars/user-images.githubusercontent.com、github.githubassets.com、gist 等），再对每条候选线路做 **TCP 连接 + TLS 证书校验（确认不是假冒 IP）+ HTTP 响应测速**，每个域名挑选延迟最低的可用 IP |
| 写入 hosts | 只维护自己标记的区块 `# >>> GitHubAccel Start >>> … # <<< GitHubAccel End <<<`，首次修改前自动备份原文件为 `hosts.ghaccel.bak`，随后刷新系统 DNS 缓存并验证解析结果 |
| 系统 DNS 诊断与修复 | 检测活动网卡的 DNS 是否无响应；异常时可一键改为 `223.5.5.5 / 223.6.6.6 / 119.29.29.29`（可还原为自动获取）。**本机当前 WLAN 的 DNS 是 `1.1.1.0`（无效地址），所有域名都会解析超时，这正是打不开 GitHub 的直接原因之一** |
| 关闭浏览器“安全 DNS”干扰 | hosts 加速会被 Chrome / Edge / Firefox 的 DoH（安全 DNS）绕过，勾选后写入对应浏览器策略使其强制走系统解析（可一键还原） |
| 登录后自动刷新 | 可创建登录触发的计划任务（最高权限、静默运行 `--auto`），每次登录后重新测速刷新最优 IP，应对 IP 随时间失效 |
| 一键还原 | “恢复默认设置”会移除 hosts 加速段、还原浏览器策略、DNS 恢复自动获取，不留残留 |

## 使用方法

1. 双击 **GitHub直连加速器.exe**，在 UAC 弹窗中点“是”（需要管理员权限写 hosts）。
2. 界面会先显示 **系统 DNS** 与 **GitHub 直连** 两项状态；直接点绿色的 **「一键加速」**。若系统 DNS 异常且勾选了“DNS 异常时自动修复”，工具会自动先修好 DNS，再测速并写入 hosts。
3. 等待约 5～10 秒，列表会逐行显示每个域名选中的 IP、延迟和结果，日志区给出总结。
4. 若浏览器之前打开过 GitHub，请**重启浏览器**（或等待 1 分钟）后再访问；`git clone`、`git pull` 等命令直接可用，无需再做设置。

## 界面选项说明（默认已勾选前两项）

- **DNS 异常时自动修复（推荐）**：检测到 DNS 无响应/是无效地址时自动改为阿里 DNS + 腾讯 DNS；不勾选则只提示不改动。
- **关闭浏览器“安全 DNS”干扰（Chrome / Edge / Firefox）**：写入三个浏览器的 DoH 关闭策略，防止 hosts 被绕过。
- **登录 Windows 后自动刷新最优线路（计划任务）**：任务名 `GitHubAccel-Auto`，登录后延迟 15 秒静默重测并刷新 hosts（日志在 `%LOCALAPPDATA%\GitHubAccel\auto.log`）。移动或删除了 exe 后请取消勾选，或把 exe 放回原路径。

## 如何还原全部改动

- 程序内点击 **「恢复默认设置」**：删除 hosts 加速段、删除本工具写入的浏览器策略、把改过的网卡 DNS 恢复为自动获取。
- 手动还原 hosts：删除 `# >>> GitHubAccel Start >>>` 到 `# <<< GitHubAccel End <<<` 之间的内容；原始 hosts 备份在 `C:\Windows\System32\drivers\etc\hosts.ghaccel.bak`。

## 常见问题

- **为什么 gist.github.com 或 raw.githubusercontent.com 显示“不可用（连接超时 / TLS 握手失败）”？**
  这类域名在部分网络环境下会被按域名（SNI）或按 IP 动态阻断，且时好时坏，任何 hosts 方案都无法保证可用。工具每次运行都会重新实测，**只写入当前确实可用的线路**，不可用的域名不会乱写、不会让情况变糟；过一段时间重新点一次“一键加速”即可重新择优。核心域名 github.com、api.github.com、codeload.github.com、github.githubassets.com 通常稳定可用。
- **点了加速，浏览器还是慢？**
  确认勾选并执行过“关闭浏览器安全 DNS”，或手动在浏览器设置里关闭“使用安全 DNS”；也可能是该网络当时对 GitHub IP 限速，稍后重新点一次“一键加速”会换更快的 IP。
- **提示写入 hosts 失败？**
  多为杀毒软件 / 安全软件锁定了 hosts 文件，放行后重试即可。
- **为什么需要管理员权限？**
  写 `C:\Windows\System32\drivers\etc\hosts`、改网卡 DNS、建计划任务都需要管理员权限，程序已内置清单自动请求 UAC，无需手动“以管理员身份运行”。

## 文件结构

```
GitHub直连加速器.exe             成品（双击即用，requireAdministrator）
使用说明.md                      本文件
GitHub直连加速器\源代码\
    Program.cs                   全部源码（C# 5 / WinForms，无第三方依赖）
    app.manifest                 正式版清单（管理员权限 + DPI 感知）
    app.test.manifest            自检版清单（普通权限，用于自动化测试）
    make-icon.ps1                生成多尺寸图标 app.ico
    app.ico                      应用图标（16/32/48/64/256 多尺寸）
    build.ps1                    一键重编译（只需系统自带 csc.exe）
```

重新编译：在 PowerShell 执行 `powershell -ExecutionPolicy Bypass -File "GitHub直连加速器\源代码\build.ps1"`。
命令行参数：`--auto`（后台静默刷新 hosts，计划任务使用）、`--selftest=报告路径`（自检，不改动系统，仅自检版可用）。

## 已验证项

- 自检（不改动系统）：DNS 诊断正确识别本机 `1.1.1.0` 异常；成功收集 69～73 条候选线路并完成 TLS 校验测速；hosts 合并 / 冲突清理 / 区块剥离逻辑通过样例校验。
- 计划任务 XML 通过 `schtasks /Create /XML` 实测创建、查询、删除成功。
- 界面布局经 UI Automation 实测：所有控件在窗口内、无重叠（2560×1440 屏幕）。
- 发布版 exe 已包含：`requireAdministrator` 清单、DPI 感知、自定义图标、版本信息（85 KB）。
