class_name DistributishApkUpdaterClient
extends RefCounted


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
