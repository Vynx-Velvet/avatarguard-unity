<div align="center">

# AvatarGuard for Unity

**Protect your VRChat avatar's mesh before you upload it.**

[Website](https://avatars.vynx.cc) · [Download the latest release](https://github.com/Vynx-Velvet/avatarguard-unity/releases) · [Changelog](CHANGELOG.md)

</div>

---

AvatarGuard scrambles your avatar's mesh on our server with a key that is unique
to that avatar. In VRChat it is built to reconstruct and look the way you made it.
In a saved copy of the file, the mesh is a tangle of unusable pieces. It makes
copying harder, not impossible.

This repository is the **Unity plugin only**, and it is MIT licensed. It is a
thin courier: it packages your mesh, sends it to be protected, and installs what
comes back. The scrambling itself runs on a separate, closed server.

> **Beta (`1.0.0-beta.3`).** Confirmed working inside VRChat on PC, mirrors included.
> Shaders vary, so keep a backup and try a protected avatar in a private world
> before you publish or sell it.

> **Quest is an experimental beta, at your own risk.** It has not been confirmed on
> a headset. VRChat only allows its own shaders on Quest avatars, so it may refuse
> the upload, show the avatar wrong, delete it, or take action on your account. A
> normal Quest version uploaded next to a protected PC avatar is not protected. Use
> a test avatar, keep a backup, and report bugs on [Discord](https://discord.gg/ZX8GdpEMVb).

Questions or bugs? Join the [Discord](https://discord.gg/ZX8GdpEMVb).

## Install

**The `.unitypackage` (easiest).** Download `AvatarGuard-1.0.0-beta.3.unitypackage`
from [Releases](https://github.com/Vynx-Velvet/avatarguard-unity/releases) and
drag it into your open Unity project. It installs under `Assets/AvatarGuard`.
To update, import the new version over the old one. Don't delete that folder:
your protected avatars use files inside it.

**Unity Package Manager (git URL).** Window > Package Manager > `+` >
Add package from git URL:

```
https://github.com/Vynx-Velvet/avatarguard-unity.git?path=Packages/com.avatarguard
```

## Quick start

1. `Tools > AvatarGuard > Open Window`, press **Connect**, and sign in with your
   email. That is the whole setup. The only thing you type is your email.
2. Select your avatar, then `Tools > AvatarGuard > Protect Selected Avatar`, and
   approve the email we send.
3. Upload with the VRChat SDK as usual.

Full usage, what is collected, privacy, and known limits are in the package
readme: [`Packages/com.avatarguard/README.md`](Packages/com.avatarguard/README.md).

## Requirements

- Unity 2022.3 (the version VRChat uses).
- VRChat Avatar SDK 3.x (the upload-time safety check turns on when it is present).

## Privacy in one line

The only personal detail AvatarGuard asks for is your email. It reads nothing
about your computer, and it never asks for your VRChat password.

## Repository layout

```
Packages/com.avatarguard/   the plugin (a UPM package)
  Editor/                   editor-only tools, enrollment, upload pipeline
  Runtime/                  the on-avatar marker component
  README.md                 full documentation
  CHANGELOG.md
```

## License

MIT, see [LICENSE](LICENSE). This covers the plugin in this repository. The
protection service is a separate, closed component.
