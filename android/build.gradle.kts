plugins {
    id("com.android.application") version "9.2.1" apply false
    id("org.jetbrains.kotlin.android") version "2.3.0" apply false
}

// Settings read by the FreeRDP engine module (its build.gradle expects them on the root project).
extra["compileApi"] = 37
extra["targetApi"] = 37
extra["minApi"] = 29
extra["toolsVersion"] = "37.0.0"
extra["ndkVersion"] = "29.0.13113456"
extra["cmakeVersion"] = "4.1.2"
extra["abiFilters"] = arrayOf("arm64-v8a", "armeabi-v7a")
extra["splitEnabled"] = false
extra["splitArchs"] = arrayOf("arm64-v8a", "armeabi-v7a")
extra["universal"] = true
// No video, audio or image codecs yet: a smaller, faster build. Add them here if sessions need them.
extra["cmakeArguments"] = arrayOf(
    "-DWITH_FFMPEG=OFF", "-DWITH_OPENH264=OFF", "-DWITH_OPUS=OFF", "-DWITH_WEBP=OFF",
    "-DWITH_JPEG=OFF", "-DWITH_PNG=OFF", "-DWITH_CJSON=ON", "-DWITH_OPENSSL=ON",
)
