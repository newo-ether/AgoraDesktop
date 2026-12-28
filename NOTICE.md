# Third-party notices

Agora Desktop adapts UI text, application artwork, provider icons and interaction patterns from [Agora for Android](https://github.com/newo-ether/Agora). See the [upstream license](https://github.com/newo-ether/Agora/blob/master/LICENSE) for that project. Provider names and marks belong to their respective owners.

## Icons

The rounded Material icons include paths adapted from AndroidX Compose Material Icons Rounded 1.7.8. The original artwork is from the Android Open Source Project and Google. The desktop client converts the vector paths for Avalonia.

The Connected Agents row uses Google's [Material Symbols Outlined apps icon](https://fonts.gstatic.com/render/v1/Material+Symbols+Outlined/24dp/apps.kt?var=opsz,wght,FILL,GRAD@24,400,0,0). Its 24 dp quadratic paths are converted to Avalonia geometry.

[Apache License 2.0](AgoraDesktop/Assets/Apache-2.0.txt)

## Fonts

The desktop client and WebUI share one Mi Outfit variable font from the Agora Android resources. The client resolves the requested weight in memory using HarfBuzz. JetBrains Mono faces are also bundled for code.

- [Outfit](https://github.com/Outfitio/Outfit-Fonts) © 2021 The Outfit Project Authors
- [JetBrains Mono](https://github.com/JetBrains/JetBrainsMono) © 2020 The JetBrains Mono Project Authors

[SIL Open Font License 1.1](AgoraDesktop/Assets/Fonts/OFL.txt)

## Token vocabulary

The context estimator bundles the same o200k_base vocabulary as Agora for Android,
repacked in rank order and compressed with Brotli. See the [tiktoken license](Agora.Execution/Generation/Tokens/O200k.LICENSE.txt).

## Dependencies

The project files list the NuGet dependencies and their versions. Each package retains its own license. FFmpeg and Poppler are optional external tools and are not bundled here.
