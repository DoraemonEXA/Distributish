class_name DistributishApkUpdaterClient
extends RefCounted


signal check_with_parameters_completed(status: String, build: int, parameters: Dictionary)


const SINGLETON_NAME := "DistributishApkUpdater"


static func is_available() -> bool:
    return Engine.has_singleton(SINGLETON_NAME)


static func configure(
    base_url: String,
    app_id: String,
    channel: String,
    public_key_pem: String,
) -> bool:
    if not Engine.has_singleton(SINGLETON_NAME):
        return false
    var plugin := Engine.get_singleton(SINGLETON_NAME)
    return bool(plugin.call("configure", base_url, app_id, channel, public_key_pem))


static func check_manually() -> bool:
    if not Engine.has_singleton(SINGLETON_NAME):
        return false
    var plugin := Engine.get_singleton(SINGLETON_NAME)
    return bool(plugin.call("checkManually"))


static func check_automatically() -> bool:
    if not Engine.has_singleton(SINGLETON_NAME):
        return false
    var plugin := Engine.get_singleton(SINGLETON_NAME)
    return bool(plugin.call("checkAutomatically"))


func check_with_parameters() -> bool:
    if not Engine.has_singleton(SINGLETON_NAME):
        return false
    var plugin := Engine.get_singleton(SINGLETON_NAME)
    if not plugin.is_connected(
        "check_with_parameters_completed",
        _on_check_with_parameters_completed,
    ):
        plugin.connect(
            "check_with_parameters_completed",
            _on_check_with_parameters_completed,
            Object.CONNECT_ONE_SHOT,
        )
    var accepted := bool(plugin.call("checkWithParameters"))
    if not accepted:
        plugin.disconnect(
            "check_with_parameters_completed",
            _on_check_with_parameters_completed,
        )
    return accepted


func _on_check_with_parameters_completed(
    status: String,
    build: int,
    parameters: Dictionary,
) -> void:
    check_with_parameters_completed.emit(status, build, parameters)
