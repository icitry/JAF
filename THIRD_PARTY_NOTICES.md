# Third-party notices

JAF's original application code is MIT licensed. Third-party components retain their own licenses.

## WinFsp

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.

Repository and source: https://github.com/winfsp/winfsp

The setup bundle uses the official, unmodified WinFsp 2.1.25156 installer from https://github.com/winfsp/winfsp/releases/tag/v2.1. The application package does not redistribute a standalone SDK DLL or copied driver.

WinFsp's license is GPLv3 with a FLOSS exception. The MIT application uses that exception under its open-source, attribution, repository-link and redistribution conditions. The full upstream license accompanies packaged releases under `licenses/WinFsp-License.txt`. Attribution and the repository link are also available through the help (?) button in JAF's Settings window.

## WiX Toolset / Burn

Copyright (c) .NET Foundation and contributors.

Build tools: WiX 3.14.1, https://github.com/wixtoolset/wix3/releases/tag/wix3141rtm. Corresponding source: https://github.com/wixtoolset/wix3/tree/wix3141rtm.

WiX/Burn components retain the Microsoft Reciprocal License (MS-RL). Its license and the pinned corresponding source archive accompany packaged application sources. The bootstrapper is unmodified; JAF's MSI and bundle definitions are part of the MIT application source.

## Media and Windows components

The filesystem, Desktop Link service, controller, generated image layout and bundled reaction media are project assets. The reaction WAVs and MP4s were originally prepared using Windows speech synthesis and FFmpeg. FFmpeg is not bundled or required by the installed application.

Windows GDI+, .NET Framework and installed Windows speech voices are platform components. Optional inference runtimes and model weights are downloaded separately from their publishers and retain their own licenses.
