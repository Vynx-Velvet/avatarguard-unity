# Changelog

All notable changes to the AvatarGuard Unity plugin are recorded here. This
project uses [Semantic Versioning](https://semver.org).

## [1.0.0-beta.3] - 2026-12-28

### Added
- **A warning before protecting for Quest.** If your Unity build platform is
  Android or iOS, the plugin explains the risks and asks you to accept them
  first. Cancel, and nothing is sent and none of your monthly avatars is used.

### Removed
- Code that tried to change how the VRChat SDK strips shaders from Quest builds.
  The plugin now leaves the SDK's Quest build step alone.

### Known limits
- Quest is an experimental beta, at your own risk, and has not been confirmed on
  a headset. VRChat only allows its own shaders on Quest avatars, so it may
  refuse the upload, show the avatar wrong, delete it or take action on your
  account. Use a test avatar and keep a backup.
- A normal Quest version uploaded next to a protected PC avatar is not protected.

PC protection has not changed. You don't need to protect your PC avatars again.

## [1.0.0-beta.2] - 2026-12-27

### Fixed
- **Protected avatars keep their own materials and shaders.** The first beta
  replaced them, which could leave an avatar plain white. If you protected an
  avatar with it, install this version and protect that avatar again.
- Protected meshes and materials are saved as assets, so the uploaded avatar
  contains them. Your original meshes and materials are not modified.
- Protecting the same avatar again starts from your original mesh.
- Facial expressions rebuild correctly.
- Installing by git URL works (the package now includes its `.meta` files).

### Added
- A hidden mark in each protected avatar, so a captured copy can be traced.

### Known limits
- Confirmed working inside VRChat on PC, mirrors included. Not yet tested on a
  Quest headset. Keep a backup.

## [1.0.0-beta] - 2026-12-26

First public beta, published so creators can test the whole flow end to end.

### Added
- One-tap **Connect** in `Tools > AvatarGuard > Open Window`: signs you in by
  email and sets up this computer and project for you. No separate enrollment
  steps.
- `Protect Selected Avatar` menu command: packages the selected avatar's mesh,
  has it protected on the server, and installs the reconstruction shader, key
  texture and animator key.
- VRChat SDK preprocess hook (active when the Avatar SDK is present): blocks an
  upload if the avatar was not protected in this session, and strips the marker
  before upload.
- Quest/Android support: mobile-safe shader output, with a PC-side validator.

### Changed (versus the internal pre-release)
- **Sign-up is now email only.** Connecting a computer and a project happens
  silently in the background and no longer sends their own approval emails. The
  one approval email you still get is the per-upload confirmation, which is what
  protects you from someone using a stolen session.
- **No machine information is collected.** The old hardware fingerprint
  (hardware id, machine name, OS, memory) is gone. Each install now identifies
  itself with a random id generated on first run.

### Known limits
- Advanced materials/shaders may not fully carry across onto the protected mesh
  yet. Test your avatar in a private world before publishing.
- Quest builds are validated on PC, not yet on a physical headset.
