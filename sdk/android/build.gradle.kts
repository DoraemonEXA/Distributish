plugins {
    id("com.android.library") version "9.1.1" apply false
    id("com.android.application") version "9.1.1" apply false
}

val godotAddon = layout.projectDirectory.dir("../godot/addons/distributish_apk_updater")

tasks.register<Zip>("packageGodotAddon") {
    group = "distribution"
    description = "Builds a ready-to-install Godot Android updater add-on."
    archiveFileName.set("distributish-godot-apk-updater.zip")
    destinationDirectory.set(layout.buildDirectory.dir("distributions"))
    isPreserveFileTimestamps = false
    isReproducibleFileOrder = true

    into("addons/distributish_apk_updater") {
        from(godotAddon) {
            include("plugin.cfg", "*.gd", "*.gd.uid", "README.md", "android/.gdignore")
        }
        into("android") {
            from({ project(":godot-plugin").tasks.named("bundleReleaseAar").get().outputs.files }) {
                include("*.aar")
                rename { "distributish-godot.aar" }
            }
            from({ project(":updater").tasks.named("bundleReleaseAar").get().outputs.files }) {
                include("*.aar")
                rename { "apk-updater.aar" }
            }
        }
    }
    dependsOn(":godot-plugin:bundleReleaseAar", ":updater:bundleReleaseAar")
}
