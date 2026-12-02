# Distributish

Distributish 用于自托管游戏和应用的发布。发布者上传安装包、资源包和补丁，用户在应用商店页面查看 Logo、版本、更新日志并下载，客户端也可以通过 HTTP 查询适用的更新。

**当前状态**：仓库是 .NET 10 Blazor Web App 骨架，首页显示 “Hello, world!”。下文记录已选定的架构。开发进度和验收步骤见 [MVP 开发清单](MVP.md)。

## 本地运行

安装 .NET 10 SDK，在仓库根目录执行：

```powershell
dotnet build Distributish.slnx
dotnet run --project Distributish --launch-profile http
```

打开 `http://localhost:5126`。开发时可使用 `dotnet watch --project Distributish`。当前模板无需配置数据库或凭据。

## MVP 架构

首版面向一台有持久磁盘的主机、一个发布团队和公开下载的应用。一次发布从后台到客户端下载只经过一个 ASP.NET Core 进程。

| 环节 | 选型与理由 |
| --- | --- |
| 页面和 API | 沿用现有 Web 项目。商店与管理页用 Blazor 静态服务器端渲染，管理页按需增加交互。Minimal API 提供发布和分发接口，与页面复用发布逻辑。通过 `Microsoft.AspNetCore.OpenApi` 生成 OpenAPI 3.1 文档。[ASP.NET Core 10 对 OpenAPI 的支持](https://learn.microsoft.com/en-us/aspnet/core/release-notes/aspnetcore-10.0?view=aspnetcore-10.0#openapi-31-support) |
| 元数据与文件 | EF Core 10 + SQLite 保存应用、版本、文件关联和发布状态。大文件流式写本地磁盘，数据库只记存储键、长度和 SHA-256。单实例、少量发布写入适合 SQLite，运维只需备份一个数据目录。[SQLite 适用场景](https://www.sqlite.org/whentouse.html) |
| 断点传输 | 上传采用 tus 1.0，服务端用 tusdotnet 磁盘存储，浏览器用 tus-js-client 直接发 HTTP 请求，绕开 Blazor 交互连接。下载由 ASP.NET Core 文件结果启用 Range，并用强 ETag 标识不可变内容。[tus 协议](https://tus.io/protocols/resumable-upload) · [服务端](https://github.com/tusdotnet/tusdotnet) · [浏览器客户端](https://github.com/tus/tus-js-client) · [Range 支持](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.http.typedresults.physicalfile?view=aspnetcore-10.0) |
| 管理权限 | 首版使用一个由部署环境提供的高熵发布密钥。管理员用它登录并取得有期限的 HttpOnly Cookie，浏览器写操作校验防伪令牌；CI 通过 HTTPS Bearer 头调用管理接口。匿名用户只能读取已发布内容。 |
| 更新协议 | 各框架共用带版本号的 JSON Manifest。CI 或游戏构建工具生成补丁，平台登记格式、起点、终点及目标完整包。客户端只选自己能应用的格式，始终可以下载匹配的完整包。 |

## 一次发布的生命周期

1. 管理员创建应用，指定渠道（如 `stable`）、展示版本、更新日志和目标平台。Release 从草稿开始。安装包用整数 `build` 比较版本，同一构建的资源用 `resource_version` 单独递增，`runtime_version` 标明资源兼容范围。
2. APK、IPA、EXE、ZIP 和 PCK 等文件均按字节保存。上传完成后，服务端计算哈希、核对长度并将文件移入最终目录。原始文件名仅用于展示和下载。Artifact 描述文件用途、平台和架构，Patch 记录两个确定版本之间的关系。
3. 发布时检查所需完整包就绪，再一次性公开版本和文件。已发布的 URL 始终指向相同字节。下载页展示完整包，更新接口按渠道、平台及架构选择版本。
4. 更新接口返回目标版本的 Manifest 和签名链接。客户端用预置公钥对清单原始字节验签，核对目标和版本，再按清单中的 SHA-256 校验文件。补丁不适用或应用失败时，从同一份清单取完整包。发布端选用 .NET 自带的 ECDSA P-256，客户端按约定的签名编码验签。[.NET 签名编码](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.dsasignatureformat?view=net-10.0)

## 单机部署

默认交付为框架依赖的发布目录。构建机运行 `dotnet publish Distributish/Distributish.csproj -c Release -o ./out`，目标机安装 ASP.NET Core Runtime 10，在发布目录中运行 `dotnet Distributish.dll`。参考部署由 Kestrel 直接提供 HTTPS，在宿主机配置监听地址和站点证书。Docker 可作为后续包装方式。[Kestrel 端点配置](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/kestrel/endpoints?view=aspnetcore-10.0)

MVP 将通过 `Distributish__DataRoot` 指定独立数据目录的绝对路径，例如 `D:\DistributishData`。把它放在程序发布目录与 `wwwroot` 之外，用于存放 SQLite、上传会话、最终文件和 Cookie 保护密钥。升级时复用这个目录。备份时停进程并复制整个数据目录，另行安全备份发布凭据与签名私钥。恢复后用原下载 URL 和 SHA-256 验证文件。

带宽或磁盘成为瓶颈时再引入 S3/R2 直传与 CDN；需要多实例写入时再评估 PostgreSQL。Velopack、Expo、Electron、Tauri 等原生 Feed，TUF 和商店信息同步列入 MVP 之后。各框架在首版可自行接入通用 HTTP 接口，原生更新器兼容性需分别实测。
