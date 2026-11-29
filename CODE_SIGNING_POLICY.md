# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- **What is signed:** `Daelink.exe`, built from this repository by GitHub Actions (`.github/workflows/build.yml`).
  The bundled scrcpy and adb binaries are the unmodified official scrcpy release and are not re-signed by this project.
- **Committers and reviewers:** [ken-muritu](https://github.com/ken-muritu) (maintainer).
- **Approvers:** [ken-muritu](https://github.com/ken-muritu). Every release is approved by hand in SignPath before signing.
- **Privacy:** Daelink does not send any data anywhere. It talks only to the phone the user connects, over the local
  USB or network link. Notifications are read on the PC and never stored or transmitted.
