<p align="center">
  <img src="src/GptPlusManager.Wpf/Assets/app-icon.png" width="96" height="96" alt="GptPlus Manager icon">
</p>

# GptPlus Manager

本地优先的 ChatGPT / Codex 多账号管理工具。Windows 桌面应用，使用 **WPF + .NET 10**。

## 功能

- **账号管理**：添加、编辑、删除、搜索，支持备注。
- **一键复制**：单击邮箱 / 密码 / 2FA 密钥 / 动态验证码即可复制到剪贴板。
- **2FA 验证码**：内置 RFC 6238 TOTP 生成，卡片实时显示验证码与 30 秒倒计时。
- **官方授权登录**：OAuth PKCE 默认请求在隐私窗口中打开。可以取消、重新打开隐私窗口或复制登录链接。
- **用量查询**：读取 5 小时与每周窗口的已用百分比、剩余百分比、实时重置倒计时。
- **订阅与重置卡**：显示套餐、订阅到期时间，以及官方发放的重置卡数量，并可直接兑换。
- **一键查用量**：批量刷新所有已授权账号。
- **定时保活**：管理器运行期间定时刷新已授权账号的用量，支持修改间隔、到期补跑和取消。
- **账号文件加密**：密码、2FA 密钥和其余账号数据随整份账号文件一起加密，默认导出加密 JSON。
- **Codex 切换**：把指定账号写入 Codex 的 `auth.json`，一键切换当前账号。
- **重启客户端**：重启 Windows 上的 ChatGPT / Codex 客户端。
- **无效账号**：标记无效并自动沉底，批量操作自动跳过。
- **排序与筛选**：默认订阅优先（Plus / Pro 在前，Free 与未知随后，无效沉底），查用量后自动重排；拖动卡片调整的是同一档内的顺序。工具栏可按套餐筛选（全部 / Plus / Pro / Free / 未知）。
- **日间 / 夜间主题**：一键切换，选择自动保存。
- **检查更新**：与 GitHub Releases 对比版本，有新版一键跳转下载页；启动时静默检查，仅在确有新版时提示。
- **第三方模型**：接入兼容 Responses API 的自建/中转模型。「官方账号 / 第三方」两个独立页面，路由模式互斥切换，密钥 DPAPI 加密。
- **供应商连接检测**：支持单独检测和批量检测，列出模型数量、延迟、检测时间和错误原因。

## 技术栈

| 组件 | 说明 |
| --- | --- |
| 运行时 | .NET 10 (LTS) |
| 界面 | WPF，纯原生控件与矢量图标，无第三方 UI 框架 |
| MVVM | CommunityToolkit.Mvvm |
| 存储 | System.Text.Json，原子写入（临时文件 + 校验 + File.Replace） |
| TOML | Tomlyn（仅用于写入前校验，编辑仍是行级手术式） |
| 令牌保护 | Windows DPAPI（CurrentUser 作用域） |
| 测试 | xUnit |

## 项目结构

```
src/GptPlusManager.Core        业务逻辑：模型、TOTP、OAuth、用量、存储、Codex、进程控制
src/GptPlusManager.Wpf         WPF 界面、ViewModel、主题与交互
tests/GptPlusManager.Core.Tests 协议、兼容性与排序逻辑测试
tests/GptPlusManager.Wpf.Tests  桌面账号服务、授权交互与供应商密钥测试
```

## 构建

```powershell
dotnet build GptPlusManager.slnx -c Release
dotnet test  GptPlusManager.slnx -c Release
```

发布为自包含单文件（目标机无需安装 .NET）：

```powershell
dotnet publish src/GptPlusManager.Wpf/GptPlusManager.Wpf.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false `
  -p:DebugType=None -p:DebugSymbols=false -o publish
```

## 数据存放位置

默认位于 `%USERPROFILE%\Documents\gptplus`：

| 文件 | 内容 |
| --- | --- |
| `accounts.json` | DPAPI 加密的账号、密码、2FA 密钥、用量缓存和排序 |
| `tokens/*.token` | DPAPI 加密的 OAuth 令牌 |
| `settings.json` | 保活开关、间隔、上次执行和下次计划时间 |
| `wpf-preferences.json` | 主题偏好 |
| `providers.json` | 第三方模型供应商定义（不含密钥） |
| `provider-secrets.json` | DPAPI 加密的第三方 API Key |
| `exports/` | 加密 JSON 备份、用户手动确认的明文清单，以及旧版导出 |

### 从旧版升级

首次成功读取旧版账号数组时，v0.9.0 会使用 [Windows DPAPI](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata) 加密，验证解密结果后原子替换旧文件。旧版程序无法读取新格式，升级后请勿再用旧版写入同一目录。无法解密时程序会停止写入并保留原文件。

「导出与备份」默认生成加密 JSON，导入前的自动备份也使用相同格式。请在原电脑、原 Windows 用户下恢复。DPAPI 无法阻止以同一用户身份运行的程序读取数据。更换系统或用户前请安排好迁移。明文清单只含邮箱、密码和 2FA 密钥，导出时需要额外确认。旧版导出文件不会自动改写，请妥善保管。

### 定时保活

单击「保活」开关，右键可选 6、8、12 或 24 小时间隔，悬停查看上次和下次执行时间。默认开启，每 8 小时一次。已有设置会沿用。启动时发现计划已过期会补跑一次，不会重复执行错过的每一轮。

程序只在运行时执行，不安装系统服务。保活依次查询已授权的有效账号，跳过正在操作或授权中的账号，按需刷新令牌。单个账号失败不影响其余账号。关闭保活会取消正在进行的任务。授权已撤销或失效时仍需手动重新登录。

## 账号与授权

- 首次授权和重新打开都使用 Windows 默认 HTTPS 浏览器。支持 Edge InPrivate、Chrome / Brave 无痕窗口和 Firefox 隐私窗口。无法启动或识别时，复制登录链接并手动粘贴到隐私窗口。程序不会主动改用普通窗口。
- 登录前请确认窗口有隐私标识。同一浏览器的多个隐私窗口可能共享登录状态。切换账号时如果仍显示旧账号，请先结束该浏览器的其他隐私会话。
- 手动添加和改邮箱时会检查重复项。更换邮箱会清除旧账号的用量缓存，旧授权保留在原邮箱下。新邮箱没有自己的授权时需要重新登录。
- 账号文件读取失败后会暂停写入。请保留原文件，在修复或恢复备份后点「重新加载」。

## 第三方模型

Codex 官方只让内置模型可用。本工具可以让你把**兼容 Responses API** 的第三方模型接进 Codex 的模型选择器。

界面分两个独立页面（左上角切换）：**官方账号** 与 **第三方**。两边互不影响 —— 切到第三方页面配置供应商，官方账号页的登录态、账号列表、用量查询照旧。

**两种路由模式互斥**（第三方页顶部的单选）：

| | 官方模式 | 第三方模式 |
| --- | --- | --- |
| 模型列表 | 内置官方目录 | 只显示你配置的第三方模型 |
| 登录态 | 使用 `auth.json` | **不动 `auth.json`**，切回来无需重新登录 |
| `config.toml` | 保持你原本的内容 | 写入 `model` / `model_provider` / `model_catalog_json` |

> 第三方模式下官方模型**不显示也不可用**——这是 Codex 本身的限制（它没有按模型选择供应商的机制）。如果你的中转站也提供官方模型名，把它们加进供应商的模型列表即可照常使用。

**保存与更新密钥**

1. 在「第三方」页填写供应商 ID、Base URL 和 API Key。可以直接粘贴密钥，也可以粘贴带 `Bearer ` 前缀的值。
2. 点「保存供应商和密钥」只保存选中的供应商，无需先添加模型，也不会重启 Codex。输入框留空会沿用原密钥。修改 Base URL 后要重新输入密钥。如果历史会话还通过原 ID 访问旧端点，请给新地址使用另一个 ID。
3. 添加并启用模型后，点「应用并重启 Codex」。确认后才保存选中的供应商并写入配置。切回官方请点「官方模式」。离开页面或切换供应商前，请先保存想保留的输入。

**连接检测**

- 打开第三方页时自动检查默认选中的已保存供应商。点「检测连接」可使用当前输入的地址和密钥，点「检测全部」检查已保存的供应商，最多同时检测 3 家，可随时取消。
- 每次只发送一次 `GET /models`，超时为 10 秒，不跟随重定向，不发送对话。检测支持 HTTPS 和本地回环 HTTP。测试结果只在当前页面显示。
- 「在线」表示能读取到模型列表。401、403、429 分别提示密钥被拒、访问受限或请求受限。部分中转站不提供模型列表，可再用单模型测试验证实际的 Responses 请求，后者可能产生用量。

**密钥注入方式**

- **命令式（默认，推荐）**：Codex 需要 token 时调用本程序 `--provider-token <id>`，密钥以 DPAPI 加密存储，`config.toml` 里**没有明文**。
- **明文写入**：使用 `experimental_bearer_token`。配置预览会遮盖此字段，实际配置和后续备份可能包含明文。切回官方会保留历史会话需要的供应商表。删除供应商只移除管理器中的定义与本地加密密钥，无法清理旧配置或备份中的明文。若密钥已泄露，请在供应商处撤销并更换。

**安全设计**：

- 每次改写 `config.toml` 前自动备份（`config.toml.<时间戳>.bak`），第三方页提供「还原备份」一键回滚。
- 只改动自己管理的键与 `[model_providers.*]` 块，**你的注释、空行与其它配置（含 `[profiles.*]` 里的同名键）逐字节保留**；写后校验，异常自动回滚。
- 切回官方模式会恢复原有顶层设置（含你自己写的 `model`），保留历史供应商表。
- 生成的模型目录放在 `~/.codex/gptplus-catalogs/`，与 `config.toml` 同处 `~/.codex`，避免目录被移动导致 Codex 无法启动。
- 模型目录结构从**你自己机器上**的官方目录克隆，因此不会随 Codex 版本升级而失配。

## 安全说明

- 未公开的 `chatgpt.com/backend-api` 接口由本项目直接调用，OpenAI 变更接口后解析可能失效。
- 授权令牌使用 Windows DPAPI 加密，只能在同一 Windows 用户下解密。
- 同时运行多个实例（或旧版本）会争用同一令牌链，程序已加入单实例与冲突检测保护。
- 本工具仅供管理你自己拥有的账号使用，请遵守 OpenAI 服务条款。
