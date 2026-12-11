# Distributish APK Updater for Godot

This add-on targets Godot 4.7 and later compatible 4.x releases. C# and GDScript
games use the same `DistributishApkUpdater` engine singleton. The game chooses
when to check. The Android SDK verifies the signed manifest and APK, shows
the download prompt, and hands installation to Android.

## Get the add-on

Extract `distributish-godot-apk-updater.zip` into the directory containing
`project.godot`. The ZIP contains the scripts and both compiled Android libraries.

To build that ZIP from the Distributish repository, run the following from
`sdk/android` with JDK 17 and Android SDK Platform 36 installed.

```powershell
.\gradlew.bat packageGodotAddon
```

The output is `build/distributions/distributish-godot-apk-updater.zip`.
The build uses Godot 4.7.0 as a compile-only dependency. For an offline build
with cached Android dependencies, pass
`--offline -PgodotAar=<absolute-path-to-godot-lib.template_release.aar>`.
The Godot Android build template contains that AAR under `libs/release/`.

## Install

1. Open the game in Godot after extracting the ZIP.
2. Enable **DistributishApkUpdater** under **Project > Project Settings > Plugins**.
3. Install the Android build template and enable **Gradle Build > Use Gradle Build**.
4. Set **Gradle Build > Min SDK** to 26 or higher.
5. In each direct-distribution APK preset, enable
   **Distributish Apk Updater > Enabled**.

Use one universal APK, with a consistent Android package name and signing
certificate across builds. Publish each APK using its Android version code
as the Distributish build number. Leave the updater option off for store APK
presets. AAB exports always omit the updater.

The installed add-on must contain both packaged libraries:

```text
addons/distributish_apk_updater/android/distributish-godot.aar
addons/distributish_apk_updater/android/apk-updater.aar
```

Both are supplied explicitly to the Android exporter. Keep them in the nested
`android` directory so Godot does not discover them independently as root-level
`addons/*.aar` libraries.

## Use from GDScript

Bundle the Distributish manifest-signing **public** key in the game. If you
use the path below, add `update/distributish-release-public.pem` to the
preset's **Resources > Filters to export non-resource files/folders**.
Use the HTTPS base URL of your Distributish server and its application ID
and channel. The Distributish app ID can differ from the Android package name.

```gdscript
var public_key_pem := FileAccess.get_file_as_string(
    "res://update/distributish-release-public.pem"
)

if DistributishApkUpdaterClient.configure(
    "https://updates.example.com",
    "my-game",
    "stable",
    public_key_pem,
):
    DistributishApkUpdaterClient.check_automatically()
```

For a settings button, call
`DistributishApkUpdaterClient.check_manually()`. Each method returns `false`
when the Android singleton is unavailable or the call cannot be accepted.

## Use from C#

Use `Engine.HasSingleton("DistributishApkUpdater")`, obtain it with
`Engine.GetSingleton`, and call the following methods:

- `configure(baseUrl, appId, channel, publicKeyPem)`
- `checkAutomatically()`
- `checkManually()`

```csharp
const string PluginName = "DistributishApkUpdater";
if (Engine.HasSingleton(PluginName))
{
    string publicKeyPem = Godot.FileAccess.GetFileAsString(
        "res://update/distributish-release-public.pem");
    GodotObject updater = Engine.GetSingleton(PluginName);
    bool configured = (bool)updater.Call(
        "configure",
        "https://updates.example.com",
        "my-game",
        "stable",
        publicKeyPem);

    if (configured)
    {
        updater.Call("checkAutomatically");
    }
}
```

A successful `configure` can be repeated with the same values. After a
successful configuration, changing values requires restarting the game.
A check returning `true` means the request was accepted. The SDK presents
the result. Manual checks provide feedback in Settings. Automatic checks
honor the SDK's 24-hour “Later” choice for that build.

## Try it in a standalone project

In the Distributish checkout, extract the same ZIP into `sdk/godot/sample/`.
Place your public key at `distributish_release_public.pem` in that directory,
then set the server URL, app ID and channel on the main scene. The included
Android APK preset already selects Gradle, API 26 and the updater. Install the
matching Android build template in Godot before exporting.

Export build 100, install it on a test device, then export build 101 with the
same signing key. Publish 101 to the configured app/channel as an
`android/universal` installer. Use **Check manually** in build 100, approve
Android's installation prompt, reopen the game and check again. The SDK should
report that build 101 is current.

The Godot 4.7 .NET editor exported the reference project as a direct APK, a
store APK and an AAB. Only the direct APK contained the native updater and
its install permission. On an Android 11 (API 30) emulator, the direct APK
upgraded from build 100 to 101 through the system installer, retained a
`user://` save marker, and queried again using version code 101. The C#
singleton example also compiled with Godot .NET 4.7.2.
