# Changelog

All notable changes to this brick will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

- Change: take sizes from the theme
- Fixed: an install no longer waits for minutes on a device adb lost; the adb server is restarted.
- Fixed: cancelling an export stops the running install.

## [3.0.0]

- Changed: an APK no longer needs `Content/assetCatalog.json`.
- Removed: `MainActivity.GetContentKey`.

## [2.3.0]

- Added: soft keyboard #505.
- Added: folder pickers for Android SDK and JDK settings.

## [2.1.1] - 2026-11-15

- Fixed: validate Android signing before compilation #367.

## [2.1.0] - 2026-11-15

- Fixed: toolchain validation #267.

## [2.0.0] - 2026-11-14

- Changed (breaking): `.ico` project icons are read from a PNG.

## [1.0.1] - 2026-11-13

- Added: first version.
