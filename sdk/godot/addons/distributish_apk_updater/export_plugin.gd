@tool
extends EditorPlugin


var _export_plugin: DistributishApkUpdaterExportPlugin


func _enter_tree() -> void:
    _export_plugin = DistributishApkUpdaterExportPlugin.new()
    add_export_plugin(_export_plugin)


func _exit_tree() -> void:
    remove_export_plugin(_export_plugin)
    _export_plugin = null


class DistributishApkUpdaterExportPlugin extends EditorExportPlugin:
    const PLUGIN_NAME := "DistributishApkUpdater"
    const ENABLED_OPTION := "distributish_apk_updater/enabled"
    const APK_EXPORT_FORMAT := 0
    const UPDATER_MIN_SDK := 26
    const GODOT_DEFAULT_MIN_SDK := 24
    const BRIDGE_LIBRARY := "distributish_apk_updater/android/distributish-godot.aar"
    const UPDATER_LIBRARY := "distributish_apk_updater/android/apk-updater.aar"


    func _get_name() -> String:
        return PLUGIN_NAME


    func _supports_platform(platform: EditorExportPlatform) -> bool:
        return platform is EditorExportPlatformAndroid


    func _get_export_options(platform: EditorExportPlatform) -> Array[Dictionary]:
        if not _supports_platform(platform):
            return []

        return [{
            "option": {
                "name": ENABLED_OPTION,
                "type": TYPE_BOOL,
            },
            "default_value": false,
        }]


    func _get_android_libraries(
        _platform: EditorExportPlatform,
        _debug: bool,
    ) -> PackedStringArray:
        if not _is_enabled_for_apk_export():
            return PackedStringArray()

        return PackedStringArray([
            BRIDGE_LIBRARY,
            UPDATER_LIBRARY,
        ])


    func _get_export_option_warning(
        _platform: EditorExportPlatform,
        option: String,
    ) -> String:
        if option != ENABLED_OPTION or not bool(get_option(ENABLED_OPTION)):
            return ""

        var warnings: PackedStringArray = []
        var preset := get_export_preset()
        if preset == null:
            return "The active Android export preset is unavailable."
        if not bool(preset.get("gradle_build/use_gradle_build")):
            warnings.append("Enable Gradle Build > Use Gradle Build for the Distributish Android plugin.")
        if not _is_apk_export():
            warnings.append("Distributish APK updates are only packaged in APK exports. Select APK as the Gradle export format.")
        if _get_min_sdk(preset) < UPDATER_MIN_SDK:
            warnings.append("Set Gradle Build > Min SDK to 26 or higher for the Distributish APK updater.")
        return "\n".join(warnings)


    func _is_enabled_for_apk_export() -> bool:
        return bool(get_option(ENABLED_OPTION)) and _is_apk_export()


    func _is_apk_export() -> bool:
        var preset := get_export_preset()
        if preset == null:
            return false
        return int(preset.get("gradle_build/export_format")) == APK_EXPORT_FORMAT


    func _get_min_sdk(preset: EditorExportPreset) -> int:
        var configured_min_sdk := str(preset.get("gradle_build/min_sdk"))
        if configured_min_sdk.is_valid_int():
            return configured_min_sdk.to_int()
        return GODOT_DEFAULT_MIN_SDK
