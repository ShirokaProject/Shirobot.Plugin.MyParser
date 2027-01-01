# AGENTS.md

给在本仓库工作的 AI 与人类的入口说明。**先读完完整架构，再改代码；偏向于收束，不造胶水。** 动手前必须先顺着相关链路读通现有职责归属、共享契约与同类实现，优先复用和收拢现有代码；发现文档与代码不一致时，以实际运行时契约和 CI 为准并同步更新文档。

## 1. 开始编写前必须先读完架构

不要只看局部文件就动手。修改任意功能前，先按链路读完相关模块：

- **入站 → 协调 → 防抖/取消**：`MyParserPlugin.cs` → `MessageParseCoordinator.cs` → `ParseTaskManager.cs` → `ParseResponseTracker.cs` → `ProviderWorkIdentity.cs`
- **链接识别与净化**：`ShareLinkDomains.cs` → `UrlRedirectResolver.cs` → `ShareLinkCleaner.cs` → 对应 `MyParser.Provider.*` 的 `Parsing/`
- **内容投递与兜底**：`UnifiedMediaMessageHandler.cs` → `ArticleDelivery.cs` / `VisualMediaDelivery.cs` / `AudioDelivery.cs` / `VideoDelivery.cs` / `CommentDelivery.cs` → `ForwardFallbackSender.cs`
- **卡片渲染与分页压缩**：`IProviderArticleCardRenderer` → `ArticlePages.cs` → `ArticleImageRendering.cs` → `RenderedCardCompression.cs` → 对应 `.axaml` / ViewModel
- **配置、日志与失败提示**：`PluginConfig.cs` → `ParseTaskLog.cs` → `ProviderFailureReporter.cs` / `ProviderStatusSender.cs`

| 文档 / 位置                                                 | 什么时候必读                               |
| ----------------------------------------------------------- | ------------------------------------------ |
| [`README.md`](README.md)                                    | 了解插件定位、支持平台与推荐宿主版本       |
| [`CHANGELOG.md`](CHANGELOG.md)                              | 整理改动、准备发版或回顾近期变更           |
| [`docs/config-reload-audit.md`](docs/config-reload-audit.md) | 修改 `PluginConfig` 或热重载逻辑           |
| [`docs/qq-music-card.md`](docs/qq-music-card.md)            | 修改网易云音乐 QQ 音卡或签名逻辑           |
| [`.github/workflows/build.yml`](.github/workflows/build.yml) / [`release.yml`](.github/workflows/release.yml) | 修改构建、打包、SDK 依赖或发布流程 |
| [`Directory.Packages.props`](Directory.Packages.props)      | 新增或调整 NuGet 依赖版本                  |

## 2. 项目结构与边界

```text
src/
  MyParser/                   主插件入口、运行时协调、投递、下载、卡片渲染与 Dashboard Cookie 页
    Runtime/                  MessageParseCoordinator、ParseTaskManager、ParseResponseTracker、ProviderCatalog、ProviderWorkIdentity
    MessageHandling/          UnifiedMediaMessageHandler、ArticleDelivery、ArticleImageReplies、Visual/Audio/Video/CommentDelivery、ForwardFallbackSender
    CardRendering/            MediaCard、CommentCard、ForwardLongImage、ProviderFailureCard、ArticleImageRendering、ArticleImageNumberBadge
    Views/                    ArticlePages、GenericMediaCard
    Downloading/              Downloader、ProviderDownloadService、LightDl、LiveReplayClipDownloader
    Services/                 ProviderFailureReporter、ProviderStatusSender、ProviderMessageSender、RenderedCardCompression、FailureLogDetails
    Dashboard/                CookieDashboardPage
  MyParser.Sharing/           跨 Provider 共享契约与工具（PluginConfig、ProviderContracts、ShareLinkDomains、ShareLinkCleaner、UrlRedirectResolver、SafeHttpTransport、ParseTaskLog）
  MyParser.Provider.*/        各平台 Provider 模块（BiliBili、Douyin、Heybox、NetEaseCloudMusic、WeixinChannels、X、YouTube），由 [MyParserProvider] 发现并编译进主插件
  SharpMP4/                   本地编解码子模块（构建前需 git submodule update --init --recursive）
scripts/
  build-release-notes.ps1     从 CHANGELOG.md 提取发布日志并校验 tag 与 csproj 版本一致
  dev.ps1 / dev.sh            本地开发辅助脚本
Tests/                        独立控制台验证项目（不在 MyParser.slnx 中，CI 仅强制运行 CookieVerification）
```

## 3. 核心不变量（必须遵守）

1. **单文件打包与共享程序集边界**：Release 发布包仅包含合并后的 `Shirobot.Plugin.MyParser.dll`。**严禁**将宿主共享程序集（`ShiroBot.SDK`、`ShiroBot.Model.*`、`Avalonia`、`SkiaSharp`、`HarfBuzzSharp`、`MicroCom`）打进发布包（CI 会直接拦截）。
2. **收束优先、严禁胶水与重复造轮子**：
   - 新增逻辑前先全局搜索同类实现、共享工具与现有契约；能直接收拢进现有模块或复用现有原语，就不新建文件、不新建平行抽象。
   - **禁止造胶水**：不新增只做参数透传、状态转发、字典包装或重复封装既有能力的 `*Helper` / `*Service` / `*Wrapper` 类与单用途接口；删掉已被替代的旧路径与死代码。
   - 配置统一定义在 `src/MyParser.Sharing/PluginConfig.cs`，修改时遵循现有 `0 为关闭` / `Min` / `Max` 命名与默认值习惯。
   - 消息入口、防抖、刷屏拉黑、禁言/撤回取消统一收口在 `MessageParseCoordinator` 与 `ParseTaskManager`。
   - 阶段耗时、跳过/失败原因统一走 `ParseTaskLog`。
3. **两段式滑动窗口防抖与刷屏拉黑**：
   - `ParseTaskManager` 对同一会话 + 适配器实例 + 解析模式先匹配原始文本 SHA-256 哈希（`QueueAsync` 内同步拦截，零任务槽位占用、零短链 HTTP 请求），未命中再经 `UrlRedirectResolver` 匹配归一化作品标识 `ProviderWorkIdentity`。
   - 重复命中必须重置窗口时间；连续触发防抖达阈值（5 次）后临时拉黑该发送者（`ParseSpamBlockSeconds`，默认 `60` 秒，设为 `0` 关闭），且不影响同群其他用户或已在执行的首次解析。
   - 保留 `IsDuplicateParse` 现有签名，避免反射测试或外部调用出现重载歧义。
4. **Provider 与投递分层**：
   - `MyParser.Provider.*` 只负责识别、解析、归一化、Cookie 校验与卡片模型构建；通用下载、转发兜底、撤回跟随、重试策略统一放在 `src/MyParser/MessageHandling/` 与 `Services/`。
   - 多页文章/图文统一实现 `IProviderArticleCardRenderer` 并复用 `ArticlePages`、`ArticleDelivery`、`ArticleImageRendering` 与 `RenderedCardCompression`（`preserveDetail` 用于长图文清晰度保护）。
5. **外部输入与网络安全**：
   - 外部链接与重定向必须经过 `SafeHttpTransport` 和 `ShareLinkDomains` 校验，禁止绕过公网目标限制或端口/协议校验。
   - Cookie、代理凭据、签名密钥、`*_cookie.txt`、`*.local.json`、`Downloads/` 等敏感或运行数据不得提交到仓库，也不得写入日志。
6. **推荐宿主版本（仅口头/文档约束）**：
   - 不在 `Directory.Build.props` 单独维护 `RecommendedShiroBotVersion` 硬校验；推荐宿主版本（当前 **ShiroBot v1.0.7**）只在 `README.md` / `CHANGELOG.md` 中说明，Release 正文直接读取构建时检出的 `.shirobot-source/Directory.Build.props` 中的 `ShiroBotProductVersion` 与 ABI 版本。
   - `MyParserPlugin.cs` 中的 `ShiroBotApiCompatibility` 为旧版元数据，当前宿主已忽略，实际兼容由 SDK 与 Model 程序集 ABI 决定。
7. **最小改动与既有风格**：
   - 改代码前先检索同类实现；不随意重构未涉及的模块；不提交未要求的无关变更。

## 4. 构建、提交与发布规范

### 4.1 本地构建

- 本地构建默认探测同级目录 `../ShiroBot` 源码 SDK（也可通过 `-p:ShiroBotSourceRoot=<路径>` 指定）。
- Windows 下若遇 `VBCSCompiler` 锁定 `ShiroBot.SDK.dll`（`CS2012`），使用单进程无共享编译参数：

```powershell
dotnet build --no-restore -p:UseSharedCompilation=false -m:1 src/MyParser/Shirobot.Plugin.MyParser.csproj
```

### 4.2 提交与 `CHANGELOG.md` / Tag 发布

- 提交前确认无密钥、Cookie、临时下载文件、构建产物混入暂存区。
- 涉及用户可感知变更时，同步更新 `CHANGELOG.md` 的 `## [Unreleased]` 段落，按 `### 新增`、`### 修复与优化`、`### 移除` 分节，语言简明中性。
- 正式发版流程：
  1. 确认 `src/MyParser/Shirobot.Plugin.MyParser.csproj` 与 `MyParserPlugin.cs` 版本号一致为 `X.Y.Z`。
  2. 将 `CHANGELOG.md` 中 `[Unreleased]` 内容整理为 `## [vX.Y.Z] - YYYY-MM-DD`。
  3. 推送 `vX.Y.Z` 标签；`.github/workflows/release.yml` 会自动运行 `CookieVerification`、打包单文件 ZIP、调用 `scripts/build-release-notes.ps1` 提取对应日志段落并校验 tag 与 csproj 版本一致后发布 GitHub Release（缺对应日志段落会直接阻断发布）。

## 5. 测试与完成标准

### 5.1 常用验证命令

按改动范围运行对应项目（均在 `Tests/` 下）：

| 改动范围                           | 命令 / 项目                                                  |
| ---------------------------------- | ------------------------------------------------------------ |
| 打包热重载与 Cookie 迁移（CI 必跑） | `Tests/CookieVerification`                                   |
| 防抖、刷屏拉黑、纯净链接、撤回、YouTube | `dotnet run --project Tests/ProviderCooldownVerification`（支持 `--clean-links` 等子参数） |
| 小黑盒解析、文章分页、开发模式     | `dotnet run --project Tests/HeyboxVerification`              |
| 卡片压缩、图片缓存、分页并发、视频投递 | `dotnet run --project Tests/CardProtocolVerification`        |
| 抖音图集、直播、转发兜底、失败提示 | `dotnet run --project Tests/DouyinGalleryVerification`       |
| 网络与媒体下载重试                 | `dotnet run --project Tests/NetworkRetryVerification`        |
| B 站卡片、CDN、评论、并发          | `dotnet run --project Tests/BilibiliCardDataVerification`    |
| 语音分段与 QQ 音卡平台解析         | `dotnet run --project Tests/VoiceDeliveryVerification`       |
| 临时下载目录与大小上限             | `dotnet run --project Tests/TemporaryDownloadVerification`   |
| 本地卡片渲染预览（非自动化测试）   | `Tests/CardPreview`                                          |

- 不再新增零散的单文件测试 `.csproj`，优先并入上述对应套件。
- 涉及 Avalonia 控件 `Measure`/`TextBlock` 的测试需按 `CardProtocolVerification` / `HeyboxVerification` 的方式初始化 `Avalonia.Headless` + `UseSkia()`。

### 5.2 完成标准（Definition of Done）

- `src/MyParser/Shirobot.Plugin.MyParser.csproj` 构建 **0 错误**（涉及 XAML/卡片改动必编译验证）。
- 新增或修改的行为有对应验证通过；未验证项在汇报中如实说明。
- `CHANGELOG.md` 与文档同改动保持一致。
- 汇报时简洁说明：改了什么、验证了什么、是否有需注意的遗留项或未验证部分。
