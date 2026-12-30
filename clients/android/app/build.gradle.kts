plugins {
    id("com.android.application")
}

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
        versionCode = 1
        versionName = "0.1.0"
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
