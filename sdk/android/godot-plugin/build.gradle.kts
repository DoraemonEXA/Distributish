plugins {
    id("com.android.library")
}

android {
    namespace = "dev.distributish.godot"
    compileSdk = 36

    defaultConfig {
        minSdk = 26
        consumerProguardFiles("consumer-rules.pro")
    }
}

dependencies {
    implementation(project(":updater"))
    val localGodotAar = providers.gradleProperty("godotAar").orNull
    if (localGodotAar != null) {
        compileOnly(files(localGodotAar))
    } else {
        compileOnly("org.godotengine:godot:4.7.0.stable")
    }
}
