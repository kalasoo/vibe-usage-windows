# Third-party notices (Windows native shell)

The native shell ships these third-party works next to its executable.

## Fonts (SIL Open Font License 1.1)

Copied unmodified from the macOS app (`vibe-usage-app/VibeUsage/Resources/Fonts`), which bundles the same files for its new panel. The license texts in `Assets/Fonts/` were taken from each project's official repository on 2026-11-28.

| Font | Files | Source | License |
|---|---|---|---|
| Schibsted Grotesk 1.100 | `Assets/Fonts/SchibstedGrotesk-{Regular,Medium,SemiBold}.ttf` | https://github.com/schibsted/schibsted-grotesk | `Assets/Fonts/OFL-SchibstedGrotesk.txt` (Copyright 2023 The Schibsted-Grotesk Project Authors) |
| JetBrains Mono 2.304 | `Assets/Fonts/JetBrainsMono-{Light,Regular,Medium}.ttf` | https://github.com/JetBrains/JetBrainsMono | `Assets/Fonts/OFL-JetBrainsMono.txt` (Copyright 2020 The JetBrains Mono Project Authors) |

Neither license declares a Reserved Font Name. Chinese text falls back to the system's Microsoft YaHei UI, which is not distributed with the app.

## Provider marks

Path data from Lobe Icons (`@lobehub/icons-static-svg` 1.104.0, https://github.com/lobehub/lobe-icons), MIT License, Copyright (c) 2023 LobeHub, as in the repository's `THIRD_PARTY_NOTICES.md`. The marks remain trademarks of their owners and only identify each product.

## WinUIEx

The panel uses WinUIEx 2.9.3 for its transparent window backdrop.

Copyright (c) 2021 Morten Nielsen

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

## Windows App SDK and .NET

The self-contained build carries the Windows App SDK runtime (Microsoft, redistributable under its license) and the .NET runtime (MIT).
