import org.jetbrains.kotlin.gradle.dsl.JvmTarget
import java.util.Properties

fun props(file: File) = Properties().apply { if (file.exists()) file.inputStream().use { load(it) } }

// Version numbers: android/version.properties (release.ps1 raises them).
val version = props(rootProject.file("version.properties"))
// Release signing key: kept outside the repo, in %USERPROFILE%\.webblocker\signing.properties.
val signing = props(File(System.getProperty("user.home"), ".webblocker/signing.properties"))

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "app.webblocker"
    compileSdk = 36

    defaultConfig {
        applicationId = "app.webblocker"
        minSdk = 26
        targetSdk = 36
        versionCode = version.getProperty("versionCode", "1").toInt()
        versionName = version.getProperty("versionName", "0.1")
    }

    signingConfigs {
        create("release") {
            if (signing.isNotEmpty()) {
                storeFile = file(signing.getProperty("storeFile"))
                storePassword = signing.getProperty("storePassword")
                keyAlias = signing.getProperty("keyAlias")
                keyPassword = signing.getProperty("keyPassword")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            if (signing.isNotEmpty()) signingConfig = signingConfigs.getByName("release")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
    }
}

dependencies {
    implementation("androidx.appcompat:appcompat:1.7.1")
    implementation("com.google.android.material:material:1.13.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20250517")   // the real org.json, for tests of the sync messages
}
