plugins {
    id("com.android.library")
    `maven-publish`
}

group = "distributish"
version = "0.1.1"

android {
    namespace = "dev.distributish.updater"
    compileSdk = 36
    defaultConfig { minSdk = 26 }
    publishing {
        singleVariant("release") { withSourcesJar() }
    }
}

publishing {
    publications {
        register<MavenPublication>("release") {
            artifactId = "apk-updater"
            afterEvaluate { from(components["release"]) }
        }
    }
    repositories {
        maven {
            name = "local"
            url = rootProject.layout.buildDirectory.dir("maven").get().asFile.toURI()
        }
    }
}

dependencies {
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
}
