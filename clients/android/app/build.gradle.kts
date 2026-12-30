import groovy.json.JsonSlurper

plugins {
    id("com.android.application")
}

// The app carries the version of the RetroArr release it ships with
val release = (JsonSlurper().parseText(
    providers.fileContents(rootProject.layout.projectDirectory.file("../../package.json")).asText.get()
) as Map<*, *>)["version"] as String
val keystore = providers.environmentVariable("ANDROID_KEYSTORE_FILE").orNull

android {
    namespace = "app.retroarr.sync"
    //noinspection GradleDependency
    compileSdk = 36

    defaultConfig {
        applicationId = "app.retroarr.sync"
        minSdk = 26
        // With 37 Android 17 wants a permission for the local network. Below that the app reaches a server at home as is.
        //noinspection OldTargetApi
        targetSdk = 36
        versionCode = release.split(".").map(String::toInt).let { (major, minor, patch) -> major * 1_000_000 + minor * 1_000 + patch }
        versionName = release
    }

    if (keystore != null) {
        val password = providers.environmentVariable("ANDROID_KEYSTORE_PASSWORD").get()
        signingConfigs.create("release") {
            storeFile = file(keystore)
            storePassword = password
            keyAlias = "retroarr-sync"
            keyPassword = password
        }
        buildTypes.getByName("release").signingConfig = signingConfigs.getByName("release")
    }

    buildFeatures {
        buildConfig = true
    }

    testOptions {
        unitTests {
            isIncludeAndroidResources = true
        }
    }
}

dependencies {
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.robolectric:robolectric:4.18.1")
    // 5.5 needs classes of Android 16 that Robolectric doesn't have.
    //noinspection NewerVersionAvailable
    testImplementation("com.squareup.okhttp3:mockwebserver3:5.4.0")
    //noinspection NewerVersionAvailable
    testImplementation("com.squareup.okhttp3:okhttp-tls:5.4.0")
}
