plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}
android {
    namespace = "tech.daelus.daelink"
    compileSdk = 37
    defaultConfig {
        applicationId = "tech.daelus.daelink"
        minSdk = 29
        targetSdk = 35
        versionCode = 10
        versionName = "0.10.0"
    }
    signingConfigs {
        create("release") {
            val ks = System.getenv("DAELINK_KEYSTORE")
            if (ks != null) {
                storeFile = file(ks)
                storePassword = System.getenv("DAELINK_KEYSTORE_PASSWORD")
                keyAlias = "daelink"
                keyPassword = System.getenv("DAELINK_KEYSTORE_PASSWORD")
            }
        }
    }
    buildTypes {
        release {
            isMinifyEnabled = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = if (System.getenv("DAELINK_KEYSTORE") != null) signingConfigs.getByName("release") else signingConfigs.getByName("debug")
        }
    }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    
}
dependencies {
    implementation("androidx.biometric:biometric:1.1.0")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation(project(":freeRDPCore"))
}
kotlin { compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) } }
