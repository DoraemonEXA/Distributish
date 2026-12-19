# Distributish

Distributish 用于自托管游戏和应用的发布。发布者上传安装包、资源包和补丁，用户在应用商店页面查看 Logo、版本、更新日志并下载，客户端也可以通过 HTTP 查询适用的更新。

**当前里程碑为 M4。** 管理员和 CI 可以发布安装包，也可以上传资源和补丁，再选择一个或多个兼容的安装包发布。用户从双语商店下载安装包，客户端通过签名清单更新。每个应用的每个渠道分别保留最近 5 次安装包发布和 5 次资源发布。单份文件最大 4 GiB，未完成上传从最近一次写入起保留 24 小时。[MVP 开发清单](MVP.md)

Android 官网分发应用可以使用仓库内的 Kotlin SDK 完成 APK 自托管检查、下载、验签和系统安装确认。首次接入和后续 APK 的复用步骤见 [Android APK 自托管更新接入](docs/android-apk-updates.md)。

Godot 4.7 及以上的游戏可以直接安装 [Godot APK 更新插件](sdk/godot/addons/distributish_apk_updater/README.md)。插件随包提供 Android SDK，游戏通过 C# 或 GDScript 决定何时检查更新。

## 本地运行

安装 .NET 10 SDK，在仓库根目录执行：

```powershell
dotnet build Distributish.slnx
dotnet test Distributish.slnx
dotnet run --project Distributish --launch-profile http
```

打开 `http://localhost:5126/admin` 进入管理页。在 `Development` 环境中，如果未配置管理员 TOTP 密钥，也没有已配对的密钥文件，点击「登录」即可进入。配置密钥后，开发环境也需要验证码。其他环境必须先配置 TOTP 才能通过浏览器登录。开发时可使用 `dotnet watch --project Distributish`。

首次访问时，页面根据浏览器的语言偏好显示英文或简体中文，未匹配时使用英文。点击页首的「简体中文」或「English」可切换当前页面的语言，选择会保存在此浏览器中。登录后，在 `/admin` 的「网站设置」可查看当前使用的数据根目录、SQLite 文件、图标目录和数据保护密钥目录，以及运行环境和认证配置状态。该面板为只读。

### 在管理页配置发布文件存储

管理员登录后打开 `/admin#release-storage`。默认使用本地磁盘。选择服务商，填入已有私有存储桶的信息和 S3 访问密钥对，再点击「测试并启用」。服务会写入、读取、校验并删除一个临时对象，同时检查分段上传列表权限。测试成功后立即生效。

| 服务商 | 填写方式 |
| --- | --- |
| Railway | 从存储桶的 **Credentials** 页复制端点、带后缀的完整桶名和密钥。寻址方式按该页选择，新桶默认使用虚拟主机式，旧桶可能使用路径式。[Railway 存储桶](https://docs.railway.com/storage-buckets) |
| Cloudflare R2 | 填账户 ID 或完整 S3 端点。区域限制桶使用控制台给出的专属端点。为该桶创建具有对象读写权限的 R2 凭据。[R2 密钥和区域端点](https://developers.cloudflare.com/r2/api/tokens/) |
| 自定义 S3 | 填 HTTPS 服务端点、桶名、签名区域和寻址方式。开发环境也接受本机回环 HTTP 端点。 |

存储桶凭据需要读取、写入、删除对象和执行分段上传（包括列出和中止分段上传）的权限。服务只清理自己记录的文件，使用独立的 `distributish/<位置 ID>/` 前缀。已有位置可在同一页面更换凭据，也可切回本地磁盘。切换只影响新建上传会话。已上传的安装包、完整资源包和补丁继续使用原位置和下载 URL，请保留旧桶和有效凭据。

部署到 Railway 等平台时，仍需为 `Distributish__DataRoot` 挂载持久卷。SQLite、密钥、Logo、签名清单和 tus 上传保存在卷中。使用私有桶时，管理页面通过预签名 URL 以 16 MiB 为一段直接上传，最大 4 GiB。浏览器或 CI 可在重启后继续同一会话。存储桶提供完整文件 SHA-256 时由服务核对，否则受信任的发布者直接从桶读回文件、计算 SHA-256 并确认。此时每份文件会多一次桶下载。备份应包括本地数据目录、签名私钥和仍被引用的存储桶对象。

在「管理 → 发布文件存储」展开已保存的存储桶，点击「编辑允许的来源」。每行填写一个管理站点来源，例如 `https://your-app.up.railway.app`。首次打开时已填入当前来源，点击「保存存储桶 CORS 设置」即可。应用使用保存的 S3 凭据读取桶的现有规则，并更新此存储位置的 GET、PUT 规则。规则的 `MaxAgeSeconds` 为 3000 秒，符合 Railway 底层存储对预检缓存时间的要求。清空后保存会移除该条规则。凭据需要 `s3:GetBucketCORS` 和 `s3:PutBucketCORS` 权限。[Railway 浏览器上传配置](https://docs.railway.com/storage-buckets/uploading-serving) · [Tigris CORS 规则](https://github.com/tigrisdata/tigris-boto3-ext/blob/main/docs/cors.md)

「测试直传和下载」先由服务器用临时对象验证预签名上传和下载，再用当前管理站点的来源检查桶对 GET、PUT 的 CORS 响应。草稿上传也会在第一段发送前检查 CORS。修正桶规则后，重新选择同一文件即可继续原上传会话。

商店和新版更新客户端访问原文件路径并加 `?direct=1`，服务检查发布状态后返回有效期五分钟的 307 重定向。用原路径可重新申请链接及续传，下载使用桶返回的 ETag。撤下发布后立即停止发放新链接，已发链接可用至到期或对象删除。旧下载地址、已确认无法直接下载的目标和 tus 客户端继续经应用传输。Railway 的桶流量免费，服务发送文件会计入服务出站用量。[Railway 计费](https://docs.railway.com/storage-buckets/billing)

要单独验证实际服务商，可使用专用测试桶，通过环境变量传入 `DISTRIBUTISH_TEST_S3_ENDPOINT`、`DISTRIBUTISH_TEST_S3_BUCKET`、`DISTRIBUTISH_TEST_S3_ACCESS_KEY` 和 `DISTRIBUTISH_TEST_S3_SECRET_KEY`。同一前缀下的 `PROVIDER` 取 `railway`、`r2` 或默认的 `custom`，`STYLE` 取 `virtual` 或 `path`，`REGION` 默认 `auto`。运行以下命令可测试分段上传、重启恢复、凭据更换、下载和清理。测试会在专属前缀上传 64 MiB 的直传样本和约 16 MiB 的 tus 样本，成功时回收文件。

```powershell
dotnet test Distributish.slnx -c Release --filter 'FullyQualifiedName~S3PackagesSurvive|FullyQualifiedName~DirectTransfersResume|FullyQualifiedName~CancelledAndExpiredDirectSessions'
```

### M1 管理认证配置

在仓库根目录运行以下命令，然后用管理员的验证器应用扫描终端里的二维码。

```sh
dotnet run --project Distributish --launch-profile http -- init-admin-totp
```

在发布目录中使用 `dotnet Distributish.dll init-admin-totp`。请使用运行服务的系统账户，并沿用服务的 `Distributish__DataRoot`。首次运行会生成一个随机密钥，保存在数据目录下的 `secrets/admin-totp.secret`。如果已设置环境变量 `Distributish__AdminTotpSecret`，命令会直接为该密钥显示二维码。重复运行可显示同一密钥的二维码。二维码可以复制管理员凭据，请在私人终端中扫描。

首次配对后启动或重启服务，打开 `/admin`，输入验证器中 `Distributish (admin)` 的 6 位验证码即可登录。CI 使用独立生成的高熵值 `Distributish__CiKey`，通过 HTTPS `Authorization: Bearer <key>` 调用管理 API。

浏览器登录成功后取得固定 12 小时会话。使用 Cookie 调用管理写接口时，还要提交页面生成的防伪令牌，JSON 请求的请求头名称为 `RequestVerificationToken`。开发环境可通过本机 HTTP 调试；非开发环境的管理页面和管理 API 要求 HTTPS。

### 通过 CI 创建草稿

开发环境在 `/openapi/v1.json` 提供管理 API 的参数、响应和认证方式。下面的 PowerShell 示例使用当前会话配置的 CI 密钥，从空数据目录创建一个 Windows x64 草稿。

```powershell
$api = 'http://localhost:5126/api/v1/manage'
$headers = @{ Authorization = "Bearer $env:Distributish__CiKey" }
Invoke-RestMethod "$api/apps" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"id":"demo","displayName":"Demo Studio","isPublicInStore":true}'
$draft = Invoke-RestMethod "$api/drafts" -Method Post -Headers $headers -ContentType 'application/json' -Body '{"appId":"demo","channelId":"stable","platform":"windows","architecture":"x64","displayVersion":"1.2.0","build":120}'
Invoke-RestMethod "$api/drafts/$($draft.id)" -Headers $headers
```

对同一目标和 build 重试创建时，`409` 响应内的 `existingReleaseId` 可用于找回草稿。更新草稿时，将上次读取的 `revision` 作为 JSON 字段 `expectedRevision` 提交；丢弃草稿时，在 DELETE 请求的查询参数中传入该值。收到修订冲突后先读回最新内容。演示应用可在管理页上传[示例 Logo](docs/demo/demo-logo.png)，也可用 `PUT /api/v1/manage/apps/demo/logo?expectedRevision=<应用修订号>` 上传 `image/png` 原始字节。

### 上传和续传安装包

浏览器在草稿页选择安装包，计算 SHA-256 后开始上传。断网或服务重启后重新打开同一草稿，选择原文件即可从已保存的偏移继续。进度达到 100% 后还需完成校验并关联草稿。直传需要发布者读回校验时，关闭页面会暂停校验，重新打开同一草稿可继续。显示「已就绪」时，新包才成为当前完整安装包。

安装包就绪时，服务会根据文件内容识别 APK 和 Windows EXE，并在同一份草稿中保存识别结果。独立 APK 使用当前 Android 更新 SDK 的目标 `android/universal`，读取完整构建号和可解析的版本名。页面另列包内原生 ABI。Windows EXE 填写 `windows` 和可读取的产品版本，EXE 自身架构供发布者选择，整数 build 沿用草稿值。目标与其他版本冲突或文件无法识别时，已校验的文件仍可使用。

发布者可以在草稿页更正平台、架构、build 和展示版本，已上传的文件会继续关联到原 Release ID。活动上传期间，平台、架构和 build 暂时锁定。手动保存的值在刷新后保留。上传替换文件会按新文件再识别一次。接入 Android 更新 SDK 的应用应使最终 build 与 APK 内构建号一致，否则客户端会拒绝安装。

CI 可通过 `GET /api/v1/manage/drafts/{id}` 读取 `currentArtifact.inspection`，通过 `PUT /api/v1/manage/drafts/{id}` 提交 `displayVersion`、`build`、`releaseNotes`、`expectedRevision` 及可选的 `platform`、`architecture`。省略的目标字段保留原值。升级前已就绪的 APK 或 EXE 可在草稿页选择「从当前文件识别」，或向 `POST /api/v1/manage/drafts/{id}/inspect-artifact` 提交 `{"expectedRevision":7}`（用草稿当前修订号替换 7）。

CI 可以沿用上例的 `$api`、`$headers` 和 `$draft`。先记录源文件摘要并取得上传会话 ID，供任务重试时查询。

```powershell
$file = Get-Item -LiteralPath './setup.exe'
$sha = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
$body = @{ build = $draft.build; fileName = $file.Name; length = $file.Length; sha256 = $sha } | ConvertTo-Json
$session = Invoke-RestMethod "$api/drafts/$($draft.id)/uploads" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
$result = Invoke-RestMethod "$api/uploads/$($session.id)" -Headers $headers
```

- CI 请求体加 `"preferDirect": true` 后，检查响应的 `direct`。若为 true，向 `/api/v1/manage/uploads/{id}/multipart/next` 发 POST。收到 `putUrl` 就按 `offset`、`length` 从源文件读取并 PUT，再请求 next。断线后用同一会话重新请求 next。若返回 `verifyUrl`，直接 GET 并核对长度，将实际计算的 SHA-256 作为 `{"sha256":"…"}` POST 到同一 multipart 路径下的 `/verify`。收到 `done: true` 后查询原会话直到 ready。管理凭据只随管理 API 请求发送。已有 tus 会话或使用本地磁盘时，direct 为 false。[CI 示例](Distributish.Tests/client/acceptance.py)
- `uploadUrl` 是 tus 创建资源的入口。首次传输使用 tus 1.0 的 `POST`，提交 `Upload-Length`，以及 `sessionId`、`releaseId`、`filename`、`sha256` 四项 `Upload-Metadata`，每个值分别按 UTF-8 编码后转为 Base64。
- `resourceUrl` 是当前会话的续传地址。用 `HEAD` 获取 `Upload-Offset`，从该偏移用 `PATCH` 提交下一段字节。tus 请求同样携带 Bearer 凭据及 `Tus-Resumable: 1.0.0`。用过期偏移收到 `409` 时重新读取偏移。建议每次发送 8 MiB。
- 字节传齐后，按原会话 ID 查询 `status`。在 `verifying` 或 `waitingRetry` 时等待服务端处理，`ready` 时读取 `artifact` 的长度与 SHA-256。校验失败、取消和过期的会话在响应中给出相应状态。原草稿及其已有安装包可继续查看。[M2 上传实现方案](docs/m2-uploads.md)

### 发布与下载完整安装包

管理员可在「网站设置」修改网站标题（1 至 60 个字符）和网站标志（PNG，最大 2 MiB，宽高各不超过 256 像素）。应用设置可填写项目简介（最多 2000 个字符）和最多 5 个项目链接。商店的应用详情页展示这些内容。

创建或编辑应用构建草稿时，可填写「外部下载链接」，指向 GitHub 发布页或第三方托管的文件。只填写链接即可发布到商店，同时上传安装包则会显示两个下载入口。客户端自动更新使用已上传并签名的安装包和资源包。CI 的应用请求支持 `description` 和 `projectLinks`（URL 数组），构建草稿支持 `externalUrl`。编辑时省略这些字段会保留原值，传入空字符串或空数组可清除对应内容。

应用管理页的「危险操作区」可丢弃草稿或删除已发布的构建及资源包。管理员先核对影响，再输入构建号或资源版本号。删除构建会从资源草稿和已发布资源的有效兼容列表中移除该构建。共享资源仍向其他兼容构建提供原签名清单和文件。失去最后一个兼容构建的资源立即停止提供更新、清单、签名、完整包及补丁下载。安装包由保留策略自然淘汰时，已安装该构建的用户仍可获取兼容资源。

「应用构建」和「资源」各自保留七天近期记录，按 UTC 状态变更时间计算。自动淘汰的版本显示「已过期」，手动删除的版本显示「已删除」，两者的文件进入后台清理队列。失去最后一个兼容构建的资源显示「已失效」和触发变更的构建号，其文件保留为私有，七天后清理。管理员可以提前删除失效资源，其记录从删除之日起再保留七天。升级后开始记录新的状态变更。

首次发布前配置签名私钥。如果部署已有签名密钥，请沿用原文件。新部署可以用以下 PowerShell 和 OpenSSL 命令在已限制访问权限的目录内生成密钥。服务进程须能读取私钥，客户端随安装包预置对应的公钥。

```powershell
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out release-private.pem
openssl pkey -in release-private.pem -pubout -out release-public.pem
$env:Distributish__SigningKeyPath = (Resolve-Path ./release-private.pem).Path
```

管理员可在草稿页核对版本、更新日志、文件名、长度和 SHA-256 后确认发布。CI 应读取已就绪草稿，核对当前包，提交所审核的修订号。下例沿用上文的 `$api`、`$headers`、`$draft` 和源文件摘要 `$sha`。

```powershell
$ready = Invoke-RestMethod "$api/drafts/$($draft.id)" -Headers $headers
if ($ready.currentArtifact.sha256 -ne $sha) { throw '当前安装包与源文件不符' }
$body = @{ expectedRevision = $ready.revision } | ConvertTo-Json
$published = Invoke-RestMethod "$api/drafts/$($draft.id)/publish" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
$url = [Uri]::new([Uri]$api, $published.downloadUrl).AbsoluteUri
curl.exe -f -C - -o setup.bin $url
```

成功返回 `200`，其中 `releaseUrl` 可分享给用户，`downloadUrl` 支持匿名 GET、HEAD 和 Range。响应丢失后可用同一 Release ID 和原请求体重试。首次发布时，草稿修订过期、有活动上传或缺少就绪包都会返回 `409`。同一应用、渠道、平台和架构的安装包 build 必须严格递增，清理旧版本也不会重置已发布的最高 build；过低时响应包含 `highestPublishedBuild`。

创建应用时须选择商店可见性，默认「私有」。管理员可在应用设置中随时切换。私有应用从商店首页隐藏，匿名访问应用页、版本页和商店 Logo 会返回 `404`。已登录的管理员可预览这些页面。CI 发布、客户端更新和已发布文件的直接下载链接均可继续使用。CI 创建应用时省略 `isPublicInStore` 会使用私有设置，更新应用时省略该字段则保留当前设置。升级前创建的应用沿用原有的公开设置。

商店首页位于 `/`，应用详情位于 `/apps/{appId}`。商店展示设为公开且已有已发布安装包的应用，只有 `beta` 的应用会标明该渠道。每个应用和渠道合计显示最近 5 次安装包发布，跨平台和架构计数。第 6 个版本首次发布成功时，最早的版本页和下载立即返回 `404`；服务在启动时及之后每 5 分钟清理其数据库记录和文件。应用名称与 Logo 取当前值。[M3 发布与下载方案](docs/m3-publishing.md)

### 发布资源与客户端查询

在应用管理页创建资源草稿，填写渠道、平台、架构、运行时和正整数资源版本。先上传完整资源包，再按需上传构建工具生成的补丁。每个补丁登记起始资源版本、源文件 SHA-256 和格式。在兼容安装包下拉框至少勾选一项并保存。发布时会重新校验所有选项和版本，若某项已退出保留期或版本冲突，草稿与文件可继续使用。

CI 使用相同的草稿和发布入口。所有路径均相对于 `/api/v1/manage`。以下示例使用资源版本 36、运行时 R。

| 操作 | 请求 |
| --- | --- |
| 创建资源草稿 | `POST /resource-drafts`，请求体为 `{"appId":"demo","channelId":"stable","platform":"windows","architecture":"x64","runtimeVersion":"R","resourceVersion":36}` |
| 上传完整资源包 | `POST /drafts/{id}/uploads`，传入 `resourceVersion`、`fileName`、`length` 和 `sha256`，按上文直传或 tus 流程上传 |
| 上传 35→36 补丁 | 在同一上传入口传入补丁文件自己的长度和摘要，另带 `"patch":{"sourceVersion":35,"sourceSha256":"<资源 35 的 SHA-256>","format":"vcdiff"}` |
| 保存兼容关系 | `GET /drafts/{id}/installers` 获取候选安装包。`PUT /drafts/{id}/installers` 提交 `expectedRevision` 和 `installerIds` 数组 |
| 发布 | 核对 `GET /drafts/{id}` 中的完整包、补丁与兼容集合，在 `POST /drafts/{id}/publish` 提交审核过的 `expectedRevision` |

客户端可以匿名请求 `/api/v1/apps/demo/updates?channel=stable&platform=windows&architecture=x64&build=121&runtime_version=R&resource_version=35`。如有较新的安装包，先返回安装包更新。客户端安装后，用实际状态再次查询。发现资源更新时，使用预置公钥校验清单原始字节的 ECDSA P-256/SHA-256 分离签名（64 字节 P1363），核对目标与兼容 build 后，选取适用的最小直达补丁。源文件不同、格式不支持或补丁应用失败时，下载同一清单中的完整包。校验目标长度与 SHA-256 后再替换本地文件。[M4 更新协议](docs/m4-updates.md) · [独立验签与更新客户端](Distributish.Tests/client/verify_update.py)

升级已有数据目录时，服务启动后为保留的安装包补签。签名文件持久保存后，安装包才进入更新查询。临时缺少私钥时，已有签名、商店和下载继续可用，新的发布返回 `409`，恢复原私钥后可重试。

### 配置渠道参数

在应用管理页的「渠道参数」面板中，点击目标渠道旁的「编辑参数」，填写需要的预设或添加自定义键值。每个应用的每个渠道独立保存一份配置，新渠道起初为空。同一渠道的所有平台和架构共用参数，保存后下次检查更新即可读到，无须重新发布。

| 可选预设 | 类型 | 供客户端判断的内容 |
| --- | --- | --- |
| `min_app_build` | 整数 | 允许运行的最低应用构建号 |
| `min_resource_version` | 整数 | 允许使用的最低资源版本号 |

**客户端自行决定是否要求更新。** 例如，最新构建号为 125，`min_app_build` 为 120，客户端可以要求 build 119 的用户更新，允许 build 120 的用户继续运行。发布 126 后，最低构建号仍为 120。资源版本同样按本地版本是否低于最低值判断。留空的预设不会下发。服务端的选包规则和 SDK 的默认更新交互保持不变。

有已发布版本的渠道通过匿名更新接口提供参数，即使应用在商店设为私有也一样。请勿填写密钥或私密信息。

CI 可以通过 [渠道参数管理接口](docs/m4-updates.md#渠道参数) 读写配置。客户端从 `/updates` 的可选 `parameters` 对象读取，包括 `no_update` 响应。参数通过 HTTPS 传输，发布清单的签名不涵盖参数。[Android SDK](docs/android-apk-updates.md) 和 [Godot 插件](sdk/godot/addons/distributish_apk_updater/README.md) 均提供静默检查接口。

## MVP 架构

首版面向一台有持久磁盘的主机、一个发布团队和公开下载的应用。一次发布从后台到客户端下载只经过一个 ASP.NET Core 进程。

| 环节 | 选型与理由 |
| --- | --- |
| 页面和 API | 沿用现有 Web 项目。商店与管理页用 Blazor 静态服务器端渲染，管理页按需增加交互。Minimal API 提供发布和分发接口，与页面复用发布逻辑。通过 `Microsoft.AspNetCore.OpenApi` 生成 OpenAPI 3.1 文档。[ASP.NET Core 10 对 OpenAPI 的支持](https://learn.microsoft.com/en-us/aspnet/core/release-notes/aspnetcore-10.0?view=aspnetcore-10.0#openapi-31-support) |
| 元数据与文件 | EF Core 10 + SQLite 保存应用、版本、文件关联和发布状态。发布文件按上传会话选定的位置存入本地磁盘或私有 S3 兼容存储桶，数据库记录位置、存储键、长度和 SHA-256。[SQLite 适用场景](https://www.sqlite.org/whentouse.html) |
| 断点传输 | 存储桶可用预签名分段直传和直接下载；本地磁盘和兼容上传采用 tus 1.0，服务端用 tusdotnet 磁盘存储，浏览器用 tus-js-client 直接发 HTTP 请求，绕开 Blazor 交互连接。下载由 ASP.NET Core 文件结果启用 Range，并用强 ETag 标识不可变内容。[tus 协议](https://tus.io/protocols/resumable-upload) · [服务端](https://github.com/tusdotnet/tusdotnet) · [浏览器客户端](https://github.com/tus/tus-js-client) · [Range 支持](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.http.typedresults.physicalfile?view=aspnetcore-10.0) |
| 管理权限 | 部署时配对管理员的验证器应用。管理员输入其中的动态验证码（TOTP）完成无密码登录，取得固定 12 小时有效的 HttpOnly Cookie。浏览器写操作校验防伪令牌。CI 通过 HTTPS Bearer 头提交独立的高熵发布密钥。两种凭据可独立启用、轮换和停用。重置或停用 TOTP 配对会使已有管理员会话失效。匿名用户只能读取已发布内容。 |
| 更新协议 | 各框架共用带版本号的 JSON Manifest。CI 或游戏构建工具生成补丁，平台登记格式、起点、终点及目标完整包。客户端只选自己能应用的格式，始终可以下载匹配的完整包。 |

## 一次发布的生命周期

1. 创建应用时自动创建 `stable` 渠道。应用可以上传一个供所有渠道、发布和发布目标共用的 PNG Logo；未上传时，服务以不可变的应用 ID 在本地确定性生成图案。管理员或 CI 在选定渠道中为一个平台和架构创建安装包草稿，填写展示版本和整数 `build`，更新日志可以稍后补写。不同目标可以独立发布。发布者可以创建独立的资源草稿，上传资源后选择至少一项兼容的安装包发布。客户端对自己的安装包精确匹配 `runtime_version`，按 `resource_version` 比较资源新旧。[发布术语](GLOSSARY.md) · [M4 开发方案](docs/m4-updates.md)
2. APK、IPA、EXE、ZIP 和 PCK 等文件均按字节保存。tus 上传由服务端计算哈希并核对长度，直传对象在存储桶内封存并按上文流程校验。原始文件名用于选择识别格式、展示和下载。安装包 Artifact 保存检测结果，草稿保存发布者最终选定的平台、架构与版本。Patch 记录两个确定版本之间的关系。
3. 发布时检查所需完整包就绪，再一次性公开版本和文件。保留期内的 URL 始终指向相同字节。每个应用和渠道分别保留最近 5 次安装包发布和 5 次资源发布。下载页展示完整包，更新接口按渠道、平台及架构选择版本。
4. 更新接口返回目标版本的 Manifest 和签名链接。客户端用预置公钥对清单原始字节验签，核对目标和版本，再按清单中的 SHA-256 校验文件。补丁不适用或应用失败时，从同一份清单取完整包。发布端选用 .NET 自带的 ECDSA P-256，客户端按约定的签名编码验签。[.NET 签名编码](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.dsasignatureformat?view=net-10.0)

## 单机部署

构建机运行 `dotnet publish Distributish/Distributish.csproj -c Release -o ./out`，目标机安装 ASP.NET Core Runtime 10，在发布目录中运行 `dotnet Distributish.dll`。由 Kestrel 直接提供 HTTPS 时，在宿主机配置监听地址和站点证书。也可以在仓库根目录运行 `docker build -t distributish .` 构建包含运行时的镜像。[Kestrel 端点配置](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-10.0)

从 M1 起，通过 `Distributish__DataRoot` 指定独立数据目录的绝对路径，例如 `D:\DistributishData`。开发环境未配置时，默认使用当前用户本地应用数据目录下的 `Distributish/dev`。首次启动时服务创建 SQLite 数据库，并在启动时自动应用待执行的迁移。配置的目录不可用时，启动失败，错误消息中给出该路径。

把数据目录放在程序发布目录与 `wwwroot` 之外，用于存放 SQLite、上传的 Logo、上传会话、最终文件和 Cookie 保护密钥。升级时复用这个目录。备份时停进程并复制整个数据目录。使用配对命令生成的管理员密钥也在目录内，请限制备份的读取权限。通过环境变量提供的管理员密钥和 CI 发布凭据需另行安全备份。签名配置 `Distributish__SigningKeyPath` 指向受保护的 P-256 PKCS#8 PEM 私钥文件，备份须包含该文件，恢复时使用同一私钥。恢复后用仍在保留期内的下载 URL 和 SHA-256 验证文件。

M1 更换应用 Logo 时保留旧 PNG，已开始读取旧文件的请求可以完成。备份目录会包含这些历史图片。

需要边缘缓存时再引入 CDN；需要多实例写入时再评估 PostgreSQL。Velopack、Expo、Electron、Tauri 等原生 Feed，TUF 和商店信息同步列入 MVP 之后。各框架在首版可自行接入通用 HTTP 接口，原生更新器兼容性需分别实测。

### 从 GitHub 部署到 Railway

1. 在 Railway 项目中选择 **Deploy from GitHub repo**，连接此仓库并使用仓库根目录。Railway 自动构建 `Dockerfile` 并使用镜像自带的启动命令。应用监听平台提供的 `PORT`，本地默认使用 `8080`。[Railway Dockerfile](https://docs.railway.com/builds/dockerfiles)
2. 为服务挂载一个持久卷到 `/data`，使用单个实例。镜像默认以 `app` 用户运行。Railway 卷由 root 持有，在服务变量中设置 `RAILWAY_RUN_UID=0` 以便写入 SQLite、上传文件和密钥。[Railway 持久卷](https://docs.railway.com/volumes)
3. 在服务的 **Public Networking** 中生成 HTTPS 域名，并设置服务变量 `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`，让管理页识别 Railway 终止的 HTTPS。此设置会信任直连方提供的转发头，请只开放 Railway HTTP 域名，将同一私有环境限于受信任服务，并保持 TCP Proxy 关闭。[Railway 公网请求头](https://docs.railway.com/networking/public-networking/specs-and-limits) · [ASP.NET Core 转发头](https://learn.microsoft.com/en-us/aspnet/core/breaking-changes/8/forwarded-headers-unknown-proxies?view=aspnetcore-10.0)
4. 部署后在私人 `railway ssh` 会话中运行 `dotnet /app/Distributish.dll init-admin-totp`，扫码后重启服务，再通过 HTTPS 打开 `/admin` 登录。需要 CI 发布时，在 Railway 服务变量和 CI 的密钥存储中设置同一个随机高熵 `Distributish__CiKey`。
5. 首次发布前，使用上文的 OpenSSL 命令在仓库外生成签名密钥，或使用现有部署的原密钥。在已关联该服务的本地 Railway CLI 中运行 `railway volume files upload ./release-private.pem /secrets/release-private.pem`。卷内路径对应容器中的 `/data/secrets/release-private.pem`，镜像已将其设为签名路径。在 SSH 会话中运行 `chmod 600 /data/secrets/release-private.pem`，向客户端分发对应公钥。[Railway 卷文件命令](https://docs.railway.com/cli/volume)
