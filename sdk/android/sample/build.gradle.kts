import groovy.json.JsonOutput

plugins {
    id("com.android.application")
}

val sampleBuild = providers.gradleProperty("sampleBuild").orElse("100").get().toInt()
val publicKeyFile = providers.gradleProperty("samplePublicKey").map { rootProject.file(it) }
val publicKeyPem = publicKeyFile.map { providers.fileContents(layout.projectDirectory.file(it.absolutePath)).asText.get() }

android {
    namespace = "dev.distributish.sample"
    compileSdk = 36

    defaultConfig {
        applicationId = "dev.distributish.sample"
        minSdk = 26
        targetSdk = 36
        versionCode = sampleBuild
        versionName = "1.$sampleBuild"
        buildConfigField("String", "UPDATE_URL", JsonOutput.toJson(providers.gradleProperty("sampleBaseUrl").orElse("http://127.0.0.1:5126").get()))
        buildConfigField("String", "UPDATE_APP", JsonOutput.toJson(providers.gradleProperty("sampleAppId").orElse("sample-app").get()))
        buildConfigField("String", "UPDATE_KEY", JsonOutput.toJson(publicKeyPem.orElse("").get()))
    }
    buildFeatures { buildConfig = true }
}

tasks.named("preBuild") {
    doFirst {
        require(publicKeyPem.orNull?.contains("-----BEGIN PUBLIC KEY-----") == true) {
            "Pass -PsamplePublicKey=<path to the Distributish PUBLIC KEY PEM> to build the sample."
        }
    }
}

dependencies {
    implementation("distributish:apk-updater:0.1.1")
}
