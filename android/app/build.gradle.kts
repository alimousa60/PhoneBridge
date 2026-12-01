plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.phonebridge"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.phonebridge"
        minSdk = 26
        targetSdk = 35
        versionCode = 1
        versionName = "1.0.0"
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
        }
    }

    buildFeatures {
        compose = true
    }

    composeOptions {
        kotlinCompilerExtensionVersion = "1.5.14"
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    packaging {
        resources.excludes += setOf("META-INF/AL2.0", "META-INF/LGPL2.1")
    }
}

dependencies {
    val composeBom = platform("androidx.compose:compose-bom:2024.06.00")
    implementation(composeBom)

    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.3")
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.8.3")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.3")
    implementation("androidx.activity:activity-compose:1.9.0")
    implementation("androidx.navigation:navigation-compose:2.7.7")

    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.ui:ui-graphics")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")

    implementation("androidx.datastore:datastore-preferences:1.1.1")

    // Networking: OkHttp (REST + WebSocket)
    implementation("com.squareup.okhttp3:okhttp:4.12.0")

    // WebRTC (ADR-9): maintained fork of org.webrtc, library only
    implementation("io.getstream:stream-webrtc-android:1.3.6")

    // QR scanning (open source, no Google services)
    implementation("com.journeyapps:zxing-android-embedded:4.3.0")

    // Biometric for MFA
    implementation("androidx.biometric:biometric:1.1.0")

    // DEFECT FIX: biometric:1.1.0 pins androidx.fragment:1.2.5, whose legacy 16-bit
    // requestCode check rejects the codes ActivityResultRegistry (activity 1.9.0)
    // generates -> IllegalArgumentException "Can only use lower 16 bits for
    // requestCode" on the first permission launch (crash at startup).
    // fragment 1.6.0+ removed that check for the Activity Result API path.
    implementation("androidx.fragment:fragment-ktx:1.8.5")

    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.1")

    testImplementation("junit:junit:4.13.2")
}
