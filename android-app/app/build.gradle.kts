import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

val localProps = Properties().apply {
    val f = rootProject.file("local.properties")
    if (f.exists()) f.inputStream().use { load(it) }
}

android {
    namespace = "com.zerodesk.app"
    compileSdk = 34

    defaultConfig {
        applicationId = "com.zerodesk.app"
        minSdk = 24
        targetSdk = 34
        versionCode = System.getenv("ZERODESK_VERSION_CODE")?.toIntOrNull() ?: 10000
        versionName = System.getenv("ZERODESK_VERSION_NAME")?.takeIf { it.isNotBlank() } ?: "1.0.0"
    }

    signingConfigs {
        create("release") {
            val ks = file("zerodesk-release.jks")
            val sp = System.getenv("ZERODESK_STORE_PASS") ?: localProps.getProperty("zerodesk.storePass")
            val ka = System.getenv("ZERODESK_KEY_ALIAS") ?: localProps.getProperty("zerodesk.keyAlias") ?: "zerodesk"
            val kp = System.getenv("ZERODESK_KEY_PASS") ?: localProps.getProperty("zerodesk.keyPass")
            if (ks.exists() && !sp.isNullOrBlank() && !kp.isNullOrBlank()) {
                storeFile = ks
                storePassword = sp
                keyAlias = ka
                keyPassword = kp
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            val relSign = signingConfigs.getByName("release")
            if (relSign.storeFile != null) {
                signingConfig = relSign
            }
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions {
        jvmTarget = "17"
    }

    packaging {
        jniLibs {
            // Keep libcloudflared.so unpacked in nativeLibraryDir so Android 10-15 SELinux permits execve
            useLegacyPackaging = true
            keepDebugSymbols.add("**/libcloudflared.so")
        }
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("com.google.android.material:material:1.12.0")
    implementation("androidx.constraintlayout:constraintlayout:2.1.4")
    implementation("androidx.recyclerview:recyclerview:1.3.2")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    implementation("com.journeyapps:zxing-android-embedded:4.3.0")
}
