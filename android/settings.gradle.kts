pluginManagement { repositories { google(); mavenCentral(); gradlePluginPortal() } }
dependencyResolutionManagement { repositories { google(); mavenCentral() } }
rootProject.name = "DaelinkCompanion"
include(":app")
// The Remote Desktop engine (FreeRDP, Apache-2.0), fetched by get-freerdp.sh at a pinned tag.
include(":freeRDPCore")
project(":freeRDPCore").projectDir = file("third_party/FreeRDP/client/Android/Studio/freeRDPCore")
