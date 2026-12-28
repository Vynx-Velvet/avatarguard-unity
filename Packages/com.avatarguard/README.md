# AvatarGuard for Unity

Protect your VRChat avatar's mesh before you upload it.

AvatarGuard scrambles your avatar's mesh on our server with a key that is unique
to that avatar. In VRChat your avatar reconstructs and looks the way you built
it. In a saved copy of the file, the mesh is a tangle of unusable pieces, and
every avatar has its own key. It makes copying harder, not impossible: an expert
with graphics-capture tools can still take a rough copy, which carries a hidden
mark that can be traced back to your avatar.

This Unity plugin is a thin courier. It packages your mesh, sends it to be
protected, and installs what comes back. The protection itself runs on the
server, not on your machine.

- Website: https://avatars.vynx.cc
- This repository is the **plugin only**, and it is MIT licensed. The server that
  does the scrambling is a separate, closed service.

> **Beta.** This is `1.0.0-beta.3`, published so creators can test the full flow.
> Please try a protected avatar in a private world before you publish or sell it.
> See [Known limits](#known-limits).

---

## What you need

- Unity 2022.3 (the version VRChat uses).
- The **VRChat Avatar SDK 3.x** in your project. The plugin works without it, but
  the upload-time safety check (which stops an unprotected avatar from going up by
  mistake) only switches on when the SDK is present.
- An email address. That is the only personal detail AvatarGuard asks for.

## Install

**Option A: the `.unitypackage` (easiest).**
Download `AvatarGuard-1.0.0-beta.3.unitypackage` from the
[Releases](https://github.com/Vynx-Velvet/avatarguard-unity/releases) page and
drag it into your open Unity project (or Assets > Import Package > Custom
Package). It installs under `Assets/AvatarGuard`.

**Option B: Unity Package Manager (git URL).**
Window > Package Manager > `+` > Add package from git URL:

```
https://github.com/Vynx-Velvet/avatarguard-unity.git?path=Packages/com.avatarguard
```

## Use it

1. **Connect.** `Tools > AvatarGuard > Open Window`, then press **Connect**. Your
   browser opens so you can sign in with your email. That is the whole setup;
   this computer and this project are prepared for you automatically. The only
   thing you type is your email.
2. **Protect.** Select your avatar in the scene, then
   `Tools > AvatarGuard > Protect Selected Avatar`. We email you to confirm it is
   really you starting this. Click the link in that email.
3. **Upload.** Upload with the VRChat SDK exactly as you normally would.

That is it. One email to sign in, and one approval email per avatar you protect.

## Pricing

You can protect one avatar a month for free. Protecting the same avatar again in
the same month does not count twice. Usage is counted against your email and your
VRChat account together, so extra email accounts do not get you extra free
protections. Sign-up uses a normal personal email; disposable and
anonymous-relay addresses are not accepted. Paid plans protect more avatars each month, see
[avatars.vynx.cc/#pricing](https://avatars.vynx.cc/#pricing).

## What AvatarGuard collects

The short version: your email, and nothing about your computer.

| Collected | Why |
|---|---|
| Your email address | To sign you in and to send the approval for each upload. |
| Your VRChat user id | Read from your own SDK sign-in, so we know the avatar is yours. You never type it. |
| Your avatar's mesh | Sent only while it is being protected. We keep a fingerprint of it (to spot a re-upload by someone else), not the mesh. |

What AvatarGuard does **not** do:

- It never asks for your VRChat password. If any tool ever does, close it.
- It never reads your hardware, machine name, OS, or file paths. The "computer"
  shown in your dashboard is just a random id generated on first run.
- It never uploads for you. Your own PC does the VRChat upload, as always.

Your sign-in and the key that links to this computer are stored with the Windows
Credential Manager (with an encrypted fallback for other platforms), not in your
project folder, so copying the project does not copy your access.

## Known limits

This is a beta. Please read these before you rely on it.

- **Keep a backup and check the look.** AvatarGuard keeps your own materials and
  shaders and adds the unscrambling to a copy of them. If it can't do that for a
  shader, it says so in the Console. It has been validated in the Unity Editor and
  in built avatar bundles, and inside VRChat on PC with mirrors. Shaders vary, so
  try a private world first.
- **Skinned meshes only.** Props that use a plain Mesh Renderer are left as they are.
- **Quest is an experimental beta, at your own risk.** It has been tested on a PC,
  never confirmed on a headset. VRChat only allows its own shaders on Quest
  avatars, so it may refuse the upload, delete the avatar or take action on your
  account. The plugin asks you to accept this before it protects a Quest avatar,
  because it can use one of your avatars for the month even if VRChat refuses the
  upload. Use a test avatar, keep a backup, and report bugs on
  [Discord](https://discord.gg/ZX8GdpEMVb).
- **A normal Quest version is not protected.** If you upload one next to a
  protected PC avatar, it can still be copied.
- Protection needs a quick email approval, so it is not instant. That approval is
  deliberate: it is what stops someone with a stolen session from protecting and
  uploading as you.

## How it fits together

```
Unity (this plugin)                 AvatarGuard server (closed)
-------------------                 ---------------------------
Open Window  ->  Connect  --------> sign in by email, set up device + project
Protect Selected Avatar  --------> you approve by email
  package mesh  ----------------->  scramble mesh with a per-avatar key,
  add unscrambling to your shaders <--  per-avatar key + hidden mark
Upload with VRChat SDK
```

A preprocess hook on the VRChat SDK upload (when the SDK is present) checks that
the avatar going up was protected in this session, then removes its marker before
upload. If you upload an unprotected avatar by accident, it stops you with a clear
message.

## Troubleshooting

- **"AvatarGuard isn't connected yet."** Open the window and press Connect.
- **Sign-in never finishes.** Make sure you opened the link we emailed and
  confirmed in the browser; the window finishes on its own within a few seconds.
- **Upload blocked by AvatarGuard.** You tried to upload an avatar that was not
  protected in this session. Run Protect Selected Avatar first.

## License

MIT. See [LICENSE.md](LICENSE.md). This covers the plugin in this repository. The
protection service is a separate, closed component.
