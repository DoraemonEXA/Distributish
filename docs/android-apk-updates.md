# Android APK 自托管更新接入

本指南面向通过官网或企业内部分发 APK 的 Android 应用。应用使用 `apk-updater` 查询 Distributish，验证服务端签名和 APK 身份，再交给 Android 系统确认安装。

首版支持 Android 8.0（API 26）及以上的单个通用 APK。AAB、拆分 APK、静默安装和 Google Play 更新不在本流程内。

## 更新流程

```text
当前 APK 的 versionCode
        │
        ▼
Distributish 更新查询 ── 没有更高 build ──► 已是最新版本
        │
        ▼
验证原始清单和 P-256 签名
        │
        ▼
下载 APK，验证长度、SHA-256、包名、签名证书和 versionCode
        │
        ▼
请求“允许来自此来源”，再显示 Android 安装确认
        │
        ▼
新 APK 启动，按实际 versionCode 再次查询
```

服务端和 Android 应用中的版本字段按下表对应。

| Android 应用 | Distributish |
| --- | --- |
| 独立的发布标识 | `appId`，例如 `sample-app` |
| `versionCode` | `build` |
| `versionName` | `displayVersion` |
| 官网稳定版 | `channel=stable` |
| 通用 APK | `platform=android`、`architecture=universal` |

`appId` 长度为 1 至 64 个字符，使用小写字母、数字和连字符，首尾为字母或数字。示例的 Android 包名是 `dev.distributish.sample`，对应的 Distributish 应用 ID 是 `sample-app`。

## 1. 准备 Distributish

生产环境应提供手机可以访问的 HTTPS 地址。数据目录、签名私钥和已发布文件必须随服务部署持久保存。

已部署的服务沿用现有清单签名密钥。仅在首次部署时，在空的密钥目录生成一对密钥，并记下公钥的绝对路径。

```powershell
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out release-private.pem
openssl pkey -in release-private.pem -pubout -out release-public.pem
$env:Distributish__SigningKeyPath = (Resolve-Path ./release-private.pem).Path
```

`release-private.pem` 只供 Distributish 使用。限制文件读取权限，并把它纳入受保护的备份。Android 应用只内置 `release-public.pem`。恢复或迁移服务时沿用原私钥，否则已经发布的 APK 无法建立一条连续的信任链。

发布签名密钥与 Android 应用签名密钥用途不同。

| 密钥 | 保存位置 | 用途 |
| --- | --- | --- |
| Distributish 私钥 | 自托管服务器 | 签署不可变的更新清单 |
| Distributish 公钥 | 每个接入 APK | 验证更新清单来自受信任服务器 |
| Android 应用签名密钥 | Android 构建和签名环境 | 让系统确认新版 APK 可以覆盖已安装应用并保留数据 |

后续版本必须使用与已安装 APK 兼容的 Android 应用签名证书，并使用更高的 `versionCode`。

## 2. 构建并引用 SDK

构建需要 JDK 17、Android SDK Platform 36 及对应的 Build Tools。通过 Android Studio 设置 SDK 路径，或设置 `ANDROID_HOME` 指向本机 Android SDK。使用仓库随附的 Gradle Wrapper，首次构建需要访问 Google Maven 和 Maven Central。以下命令从仓库根目录开始。

```powershell
Set-Location ./sdk/android
./gradlew.bat :updater:publishReleasePublicationToLocalRepository
```

生成的 Maven 仓库位于 `sdk/android/build/maven`。也可以把整个目录复制给其他项目使用。接入应用在 `settings.gradle.kts` 中加入仓库，再在应用模块的 `build.gradle.kts` 中声明依赖。若应用也发布到 Google Play，仅在官网分发构建的依赖配置中引入此包，例如已有 `direct` 产品风味时用 `directImplementation`。[Play 安装权限政策](https://support.google.com/googleplay/android-developer/answer/12085295)

在 Windows 上，从 `sdk/android` 运行以下命令可单独打包 0.2.1。接入方解压后，把含有 `distributish/` 子目录的目录作为 Maven 仓库地址。已接入旧版的应用可以将新版本目录合并到原本地仓库，再更新依赖版本。

```powershell
tar.exe -a -cf ./build/apk-updater-0.2.1-maven.zip -C ./build/maven distributish/apk-updater/0.2.1
```

```kotlin
dependencyResolutionManagement {
    repositories {
        google()
        mavenCentral()
        maven {
            url = uri("D:/path/to/Distributish/sdk/android/build/maven")
        }
    }
}
```

```kotlin
dependencies {
    implementation("distributish:apk-updater:0.2.1")
}
```

SDK 的 AAR 通过 Manifest 合并声明联网、请求安装 APK 所需的权限，以及内部安装组件。构建后检查最终 Manifest，确认官网分发构建包含以下权限。

```xml
<uses-permission android:name="android.permission.INTERNET" />
<uses-permission android:name="android.permission.REQUEST_INSTALL_PACKAGES" />
```

普通业务 APK 不应为了调试而全局启用明文网络。生产地址必须使用 HTTPS。

## 3. 初始化和检查更新

把 `release-public.pem` 复制到接入应用的 `app/src/main/res/raw/distributish_release_public.pem`。配置中的 `appId` 和渠道必须与 Distributish 发布目标完全一致。SDK 固定使用 `platform=android` 和 `architecture=universal`。

```kotlin
import dev.distributish.updater.DistributishUpdater
import dev.distributish.updater.UpdateCheckResult
import dev.distributish.updater.UpdateConfig
import dev.distributish.updater.UpdateTrigger

val publicKeyPem = resources
    .openRawResource(R.raw.distributish_release_public)
    .bufferedReader()
    .use { it.readText() }

val updater = DistributishUpdater(
    applicationContext,
    UpdateConfig(
        baseUrl = "https://updates.example.com",
        appId = "sample-app",
        publicKeyPem = publicKeyPem,
        channel = "stable"
    )
)
```

设置页的“检查更新”按钮可以直接调用默认提示流程。

```kotlin
updater.checkAndPrompt(
    activity = this,
    trigger = UpdateTrigger.MANUAL
) { result ->
    when (result) {
        is UpdateCheckResult.Available -> Unit
        UpdateCheckResult.NoUpdate -> Unit
        is UpdateCheckResult.Failed -> android.util.Log.w("Updater", result.error.message, result.error)
    }
}
```

应用启动完成后可以发起自动检查。

```kotlin
updater.checkAndPrompt(
    activity = this,
    trigger = UpdateTrigger.AUTOMATIC
) { result ->
    // 可选的诊断记录。默认 UI 已处理用户操作。
}
```

用户选择“稍后”后，同一目标 build 的自动提示会暂停 24 小时。手动检查不受这个间隔限制。进入“允许来自此来源”设置后返回应用时，SDK 会重新检查授权并继续当前安装流程。

应用决定何时检查更新。SDK 负责缓存、续传和清理文件，默认提示会根据本地文件显示“下载更新”“继续下载”或“安装更新”。用户取消系统安装或未授予安装权限后，已经下载的 APK 会保留。再次检查并选择“安装更新”时，SDK 会重新验证文件并请求系统确认。应用无需自行管理 APK 路径或下载进度。

自定义提示界面时，使用 `check()` 获取已验签的更新。保存返回的 `offer`，在用户点击下载时，将它和当前 Activity 传给同一个 updater 实例。

```kotlin
updater.check { result ->
    when (result) {
        is UpdateCheckResult.Available -> {
            downloadButton.text = "下载 build ${result.offer.build}"
            downloadButton.setOnClickListener {
                updater.downloadAndInstall(this, result.offer)
            }
        }
        UpdateCheckResult.NoUpdate -> Unit
        is UpdateCheckResult.Failed -> Unit
    }
}
```

回调在主线程执行。`downloadAndInstall()` 在主线程调用，返回 `true` 表示已接受下载。SDK 在应用进程内共用下载和安装状态。旋转屏幕后，新的 Activity 会显示当前下载百分比。下载完成后，SDK 从前台 Activity 继续安装。Android 准备安装期间切到后台，用户返回应用后可继续系统确认。默认界面提供英文和简体中文资源，宿主可覆盖对应的 `distributish_*` 字符串。

应用需要自行解释渠道参数时，调用 `checkWithParameters()`。返回值同时包含原有 `UpdateCheckResult` 和只读参数集合。参数值分别是 `StringValue`、`LongValue` 或 `BooleanValue`，整数保留完整的 64 位精度。无更新时也会返回参数，未配置时返回空集合。

```kotlin
import dev.distributish.updater.UpdateParameterValue

updater.checkWithParameters { response ->
    val installedBuild = BuildConfig.VERSION_CODE.toLong()
    val minimumBuild =
        (response.parameters["min_app_build"] as? UpdateParameterValue.LongValue)?.value
    val isBelowMinimumBuild = minimumBuild != null && installedBuild < minimumBuild
    val showUpdateBanner =
        (response.parameters["show_update_banner"] as? UpdateParameterValue.BooleanValue)?.value == true

    when (val result = response.result) {
        is UpdateCheckResult.Available -> {
            // result.offer.build 是更新目标，installedBuild 才是当前已安装版本。
            android.util.Log.i(
                "Updater",
                "target=${result.offer.build}, belowMinimum=$isBelowMinimumBuild, banner=$showUpdateBanner"
            )
        }
        UpdateCheckResult.NoUpdate -> Unit
        is UpdateCheckResult.Failed -> Unit
    }
}
```

SDK 不解释或执行参数策略。预设键只有 `min_app_build` 和 `min_resource_version`，两者都是 64 位整数。客户端应分别用当前已安装的 app build 和当前资源版本与阈值比较。更新结果中的 `offer.build` 是可下载的目标 build，不能代替当前已安装 build 参与最低版本判定。其他名称是普通自定义参数，可使用字符串、布尔值或 64 位整数。`check()`、`checkWithParameters()` 和默认提示同时调用时会合并为同一次网络检查，每个调用者都会收到结果。

参数来自更新发现响应，不属于签名清单。生产环境必须使用 HTTPS，应用不应将这些参数当作加密签名的安全断言。已签名清单、APK 身份验证和下载完整性检查保持不变。

## 4. 发布两个测试版本

先用仓库中的示例应用完成 build 100 到 101 的真实更新。两个 APK 使用相同的 debug 签名和包名。以下命令在 `sdk/android` 目录执行，并传入刚生成的公钥绝对路径。

```powershell
./gradlew.bat :sample:assembleDebug -PsampleBuild=100 '-PsamplePublicKey=D:\keys\release-public.pem'
Copy-Item ./sample/build/outputs/apk/debug/sample-debug.apk ./sample-100.apk

./gradlew.bat :sample:assembleDebug -PsampleBuild=101 '-PsamplePublicKey=D:\keys\release-public.pem'
Copy-Item ./sample/build/outputs/apk/debug/sample-debug.apk ./sample-101.apk
```

连接真实 HTTPS 服务时，可以覆盖示例的服务地址和应用 ID。

```powershell
./gradlew.bat :sample:assembleDebug `
    -PsampleBuild=100 `
    '-PsamplePublicKey=D:\keys\release-public.pem' `
    -PsampleBaseUrl=https://updates.example.com `
    -PsampleAppId=sample-app
```

1. 构建 `versionCode=100` 的 APK 并安装到设备。
2. 在应用中写入一项验收数据，升级后用于确认数据仍存在。
3. 构建 `versionCode=101`、`versionName=1.101` 的完整签名 APK。
4. 登录 Distributish 管理页面并创建应用。应用 ID 使用 `sample-app`，创建时会自动得到 `stable` 渠道。
5. 创建应用构建草稿。填写 `platform=android`、`architecture=universal`、展示版本 `1.101` 和 build `101`。
6. 上传 build 101 的 APK。页面显示“已就绪”后，核对文件名、长度和 SHA-256，再发布草稿。
7. 在 build 100 中手动检查更新，选择“稍后”后重新手动检查并完成安装。
8. 启动 build 101，确认验收数据仍存在，再次检查应显示已是最新版本。

通过管理 API 自动发布时，创建草稿的请求体采用同一组目标值。

```json
{
  "appId": "sample-app",
  "channelId": "stable",
  "platform": "android",
  "architecture": "universal",
  "displayVersion": "1.101",
  "build": 101,
  "releaseNotes": "验证自托管 APK 更新"
}
```

创建上传会话时使用草稿当前的 `build`。独立 APK 就绪后，服务从包内读取完整构建号和可解析的版本名，并填写 `android/universal`。发布前读取最新草稿，核对 `currentArtifact` 和最终发布值。若手动修改了 build，应确保它与 APK 内的构建号一致，否则 SDK 会拒绝安装。将已核对的 `revision` 作为 `expectedRevision` 提交到 `/api/v1/manage/drafts/{id}/publish`。完整上传和续传协议见根目录 README 的“上传和续传安装包”。

只填写外部下载链接的发布不会进入自动更新查询。自托管 APK 更新必须上传完整 APK，让服务生成签名清单。

## 5. 更新接口

客户端使用匿名请求，不携带管理 API 的 Bearer 凭据。

```http
GET /api/v1/apps/sample-app/updates?channel=stable&platform=android&architecture=universal&build=100
```

发现更新时返回最新的适用 build。服务不会依次返回中间版本。

```json
{
  "status": "update",
  "manifest_url": "/api/v1/releases/00000000-0000-0000-0000-000000000000/manifest.json",
  "signature_url": "/api/v1/releases/00000000-0000-0000-0000-000000000000/manifest.sig",
  "parameters": {
    "show_update_banner": true,
    "min_app_build": 100,
    "min_resource_version": 35
  }
}
```

参数属于渠道，服务端不用它们筛选更新或强制客户端行为。没有更高 build 时返回以下内容。客户端 build 高于服务器版本、目标渠道不匹配或架构不匹配也会得到这个结果。已配置参数时，`no_update` 响应同样携带 `parameters`。

```json
{"status":"no_update"}
```

安装包清单使用 `schema_version=1`。字段名使用 snake_case。

```json
{
  "schema_version": 1,
  "release_id": "00000000-0000-0000-0000-000000000000",
  "kind": "installer",
  "app_id": "sample-app",
  "channel": "stable",
  "platform": "android",
  "architecture": "universal",
  "build": 101,
  "full": {
    "id": "00000000-0000-0000-0000-000000000000",
    "url": "/api/v1/artifacts/00000000-0000-0000-0000-000000000000/download",
    "file_name": "sample-101.apk",
    "length": 1234567,
    "sha256": "0123456789ABCDEF..."
  }
}
```

SDK 对清单和 APK 执行以下验证。

1. 使用 APK 内置的 P-256 公钥验证原始 JSON 字节和 64 字节 IEEE P1363 签名。
2. 核对 `schema_version`、`kind`、`app_id`、`channel`、`platform` 和 `architecture`。
3. 要求清单 build 高于已安装 `versionCode`。
4. 下载 APK 并核对签名清单中的长度和 SHA-256。
5. 核对 APK 的包名、签名证书和 `versionCode`，然后才交给 `PackageInstaller`。

清单及其中的下载 URL 必须是同站点的根相对路径。对象存储可以返回一次 HTTPS 307 跳转。SDK 不会把认证头转发到对象存储。

SDK 在应用私有目录中按 build 和清单中的 SHA-256 区分下载。网络中断或应用进程终止后，用户下次接受同一更新时，SDK 会从 `.part` 文件的实际长度发起 HTTP Range 续传。服务器返回完整响应时，SDK 会从零重新写入。临时对象存储链接过期后，SDK 会从清单中的原始 Artifact 地址重新申请下载。

再次检查更新仍会请求更新信息，发现更新时会重新获取清单和签名。命中完整缓存时无需再次请求 APK。SDK 会核对长度和 SHA-256，并在安装前检查 APK 身份。校验失败的文件会被删除。取消系统安装或拒绝来源授权只结束本次安装，重启应用后仍可复用有效文件。成功升级后，SDK 在确认实际安装的 build 已达到目标时清理缓存。

检查成功后，SDK 会清理已撤回或已被替代的 APK 和部分文件，并保留当前更新可复用的文件、正在下载的文件和待安装的 APK。收到 `no_update` 时也会清理。网络请求或清单验证失败时，SDK 仅清理已安装 build 及更早版本的过期文件，保留可供重试的下载。

## 6. 本地开发连接

生产服务使用 HTTPS。本机验收时，示例的 debug 构建允许通过 HTTP 访问 `127.0.0.1`。Android 设备的环回地址指向设备自身，用 `adb reverse` 将设备端口转发到电脑上的 Distributish。

在已设置 `Distributish__SigningKeyPath` 的终端回到仓库根目录，运行 `dotnet run --project Distributish --launch-profile http`。保持服务运行，在第二个终端从仓库根目录执行以下命令。仅初次安装 build 100 使用 `adb install`，101 的安装由应用内更新触发。

```powershell
adb reverse tcp:5126 tcp:5126
adb install ./sdk/android/sample-100.apk
```

示例的 debug 构建默认使用 `http://127.0.0.1:5126`，并只为环回地址放行明文流量。先运行上面的 `adb reverse`，再安装 `sample-100.apk`。使用真机访问局域网 IP 时仍应配置 HTTPS，并通过 `-PsampleBaseUrl` 指定地址。

## 7. 状态和排错

| 现象 | 含义与检查项 |
| --- | --- |
| 已是最新版本 | 当前目标没有更高 build。核对渠道、平台和架构是否与发布目标一致。 |
| HTTP 404 | `appId` 不存在，或该应用尚无已发布版本。只有草稿时也会返回 404。 |
| HTTP 400 | 查询参数非法。检查 build、渠道和架构。 |
| 清单验证失败 | APK 内置公钥与服务器私钥不匹配，清单被修改，或发布目标与客户端配置不同。 |
| APK 验证失败 | 下载不完整、摘要不符、包名不符、Android 签名不兼容，或 APK 的 `versionCode` 与清单 build 不一致。 |
| 无法覆盖安装 | 新旧 APK 的包名或 Android 应用签名不兼容。卸载会清除应用私有数据，不应作为正常升级步骤。 |
| 没有出现安装授权 | Android 8 及以上按安装来源单独授权。确认最终 Manifest 包含 `REQUEST_INSTALL_PACKAGES`。 |
| 下载返回 404 | 发布已删除或已退出保留范围。重新检查更新，避免继续使用旧清单。 |
| 下载返回 503 | 自托管文件存储暂时不可用。保留旧版本并稍后重试。 |

## 8. 验收记录

设备回归使用本地 Maven 中的 AAR、一次性的清单密钥和环回 HTTP 服务。在 `sdk/android` 目录先发布 AAR，再连接 API 33 及以上的测试设备。设备应已解锁，并且未安装 `dev.distributish.sample`。以下命令需要 Python 3、OpenSSL、adb 和 JDK 的 jdb。

```powershell
python tests/rotation.py <adb-serial>
python tests/storage_cleanup.py <adb-serial>
python tests/process_death.py <adb-serial>
```

旋转用例在 APK 传输中途暂停服务响应，待屏幕方向改变并显示相应下载百分比后再发剩余字节。缓存用例检查系统取消、拒绝授权、缓存损坏、进程中断后的 Range 偏移、安装成功和更新检查后的文件清理。可以在设备序列号后加 `cancel`、`permission`、`corrupt` 或 `resume` 单独运行对应场景。进程恢复用例在系统 `PackageInstaller.Session.commit` 处设置断点，检查重新进入应用后仍使用同一个安装会话。

**2026-12-20，SDK 0.2.1。** 在 Android 15（API 35）模拟器上，0.2.0 取消系统安装后重启应用并重试，共请求两次 APK。换用 0.2.1 后完成以下验证。

- 取消系统安装或拒绝来源授权后重启，再次确认安装。两种场景从 build 100 升至 101 各只请求一次 APK，升级后已清理缓存。保持长度不变并修改一个字节后，SDK 重新下载了完整 APK。清单签名和摘要正确但 APK 内的构建号不符时，SDK 拒绝安装并删除文件。
- 传输中终止应用，重启后发出 `Range: bytes=65536-`，服务返回 HTTP 206。英文和简体中文均显示对应的下载、继续和安装按钮。使用系统返回键关闭安装确认后也可复用 APK。
- 8 个存储场景、旋转测试和两个安装会话进程恢复场景均通过。41 项 JVM 测试通过。与 0.2.0 对比，14 个公开类型的签名保持不变。
- 独立示例从本地 Maven ZIP 离线构建成功。Godot 4.7.2 在临时示例工程中导入插件并注册脚本，插件和 Maven ZIP 包含相同的 SDK AAR。

**2026-12-20，SDK 0.2.0。** 离线运行 38 项 SDK JVM 测试，覆盖更新和 `no_update` 中的字符串、布尔值、64 位整数、缺省空参数、只读集合和非法 JSON 类型。已生成本地 Maven `apk-updater:0.2.0` 和 Godot add-on ZIP，示例 APK 使用 0.2.0 坐标离线构建成功。Godot 4.7.2 在包含完整 add-on 的临时工程中完成脚本注册和导入；打包后的桥接 AAR 使用 `java.lang.Long` 声明 signal 构建号，并向 `Dictionary` 写入装箱后的 `Long`。与 0.1.2 AAR 的公开字节码对比确认，旧 `check()`、`checkAndPrompt()` 和 `UpdateCheckResult.NoUpdate` 签名保持不变。本次未执行 Android 设备安装验收。

**2026-12-08，SDK 0.1.2。** 在 Android 15（API 35）模拟器上，用 Handila 评审所用的 0.1.1 AAR 复现了旋转后进度消失和 `no_update` 后遗留 build 999 部分文件。换用 0.1.2 AAR 后完成了以下验证。

- 示例应用接收 64 KiB 后暂停传输，旋转后的界面显示 7%。恢复传输后，经一次查询、一次 APK 下载和系统确认，应用从 build 100 升至 101，原有数据仍在。
- 已验签的更新保留匹配摘要的部分文件，同一 build 下摘要不同的部分文件被清理。`no_update` 清理已撤回的文件，HTTP 503 保留可重试的字节。下载暂停时从另一个 Activity 发起检查，过期文件被删除，正在下载的文件摘要保持一致，继续传输后出现系统安装确认。
- 提交安装时终止进程，以及在后台收到确认回调后终止进程，两种情况下重新进入应用都恢复了原安装会话并显示系统确认。
- 35 项 SDK JVM 测试通过。Handila 提交 `8d50ac2` 的独立副本从 0.1.2 Maven ZIP 离线构建了 debug APK。

**2026-12-08，SDK 0.1.1。** Android 15（API 35）模拟器上的示例应用使用英文，下载中旋转后经系统确认从 build 100 升至 101，应用私有数据仍在。提交安装前停止进程再打开应用，系统显示原会话的确认页。另一次测试在后台收到确认回调，桌面保持可见。此时终止示例进程再打开应用，系统仍显示原会话的确认页。Handila 的独立工作副本也通过本地 Maven 坐标离线构建了 debug APK。

**2026-12-08，SDK 0.1.0。** 独立 Gradle 消费工程通过本地 Maven 坐标引入 AAR，构建了 `dev.distributish.sample` 的 1.100 和 1.101。自托管 Kestrel 使用仓库版本 `c647e27`、临时 SQLite 和本地文件目录。设备为 Android 15（API 35）的 `sdk_gphone64_x86_64` 模拟器，使用 `adb reverse` 访问服务。

| 核对项 | 实际结果 |
| --- | --- |
| APK 与签名清单 | 两个 APK 的应用签名证书 SHA-256 相同，为 `6c8404a9b9305151499bf057289bf5cc962c57a4f1cd89b6bc60b46e9a877b0e`。服务端发布的 build 101 长度为 882414 字节，清单 SHA-256 与 APK 的 `cb593c8274696930ea86e3a4f7aab493d58008dc81b896830d3a943c43309e47` 一致。 |
| 安装与数据保留 | `adb` 首装 100 后写入 `Distributish100`。应用下载 101，在 Android 设置中允许安装来源，经系统确认安装。重开后系统报告 `versionCode=101`、`versionName=1.101`，原数据可读，手动检查显示已是最新。[升级后的主界面](demo/android-installed-101.png) · [再次检查结果](demo/android-updated-101.png) |
| 用户取消 | 在同一 API 35 设备走通“稍后”后手动重查、拒绝来源授权后重试，以及在系统安装页取消后重试。取消时 build 保持 100，原数据仍可读。 |
| 接入复现 | 将 Maven ZIP 解压到单独目录。在另一个仅含应用模块的 Gradle 工程中，以该目录为 SDK 仓库，在常规 Android 工具依赖已缓存的情况下离线构建 101 成功。 |
| HTTP 与签名协议 | 21 项 JVM 测试通过，覆盖验签、目标匹配、错误公钥、损坏文件、Range 中断续传、重复下载与 307 跳转约束。真实服务也验证了 build 100 返回更新，101 返回 `no_update`。 |
| 设备上的失败与恢复 | 断网后提示检查失败，恢复连接点“重试”得到最新状态。分别发布清单 build 与 APK 不符的 102、包名不同的 103、签名证书不同的 104；SDK 均在系统安装前拒绝，已安装版本保持 101，原数据仍在。 |
| 已退出保留窗口 | 设备先取得 105 的更新提示，再发布后续版本使 105 退出服务器保留窗口。点下载收到 HTTP 404，点“重新检查”后提示最新 build 110。 |

下一款 APK 验收时记录以下信息。

- Distributish 服务版本和基础 URL
- 设备或模拟器型号、Android 版本和 API 级别
- build 100 与 101 的包名、`versionCode`、`versionName` 和签名证书 SHA-256
- 服务端 `appId`、渠道、平台和架构
- 更新查询、下载、来源授权、系统安装确认和升级后再次查询的实际结果
- 用户选择稍后、拒绝来源授权、取消安装、网络中断和存储不足时的实际行为
- 修改清单、签名、APK 字节、包名、签名证书和 `versionCode` 后的拒绝结果

自动化构建和 JVM 单元测试可以验证协议代码，无法代替 Android 系统安装确认和进程替换的设备验收。

## 9. 接入下一款 APK

完成首个示例验收后，按此清单接入下一款应用。

- [ ] 为应用选择唯一的 Distributish `appId`。
- [ ] 确认官网分发构建使用固定包名和受保护的 Android 应用签名密钥。
- [ ] 把 `versionCode` 映射为 Distributish build，并保证每次发布严格递增。
- [ ] 在应用中加入 Maven 依赖和 Distributish 公钥。
- [ ] 配置 HTTPS 服务地址、`appId` 和 `stable`。SDK 固定查询 `android/universal`。
- [ ] 加入用户可找到的“检查更新”入口，并在启动完成后调用自动检查。
- [ ] 检查最终 Manifest 中的联网和安装权限。
- [ ] 发布两个使用同一包名和兼容签名的测试 APK。
- [ ] 在目标 Android 版本的设备上完成低版本到高版本更新并确认数据保留。
- [ ] 保存验收记录后再用于正式发布。

同一 Distributish 部署可以让多个 APK 共用服务端发布签名公钥。每款 APK 仍使用自己的 `appId`、包名、Android 应用签名密钥和版本序列。接入新 APK 不需要修改 SDK 源码。
