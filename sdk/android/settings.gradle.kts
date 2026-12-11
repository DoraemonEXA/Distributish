pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        exclusiveContent {
            forRepository { maven { url = uri(rootDir.resolve("build/maven")) } }
            filter { includeModule("distributish", "apk-updater") }
        }
        google()
        mavenCentral()
    }
}

rootProject.name = "distributish-android"
include(":updater", ":godot-plugin", ":sample")
