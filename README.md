# JAF

[Link to the video](https://youtu.be/9MH89tuJu-M)

JAF (Just Another File) is just that, and maybe a bit more.
By default, it creates a `hello.txt` file on your Desktop, which can supply text, pictures, audio, video, or C source depending on the program opening it.

It remembers interactions and can reject edits, changes your words, mirrors pictures and/or hides their contents. 
Be nice to it and it will be more willing to cooperate. Otherwise, get ready to fight over your file.

## Install

#### Requirements

- Windows 10 or 11, x64.
- .NET Framework 4.8.

WinFsp is included in setup. Developer Mode, a compiler, and a language model are not required to use JAF.

#### Installation steps

1. Extract `JAF-0.1.0-windows-x64.zip`.
2. Run `JAFSetup.exe` and approve the Windows prompt.
3. Complete setup. Restart Windows if setup requests it.
4. Launch **JAF** from Start. It creates `hello.txt` on your Desktop.

## Use

- Open `hello.txt` in Notepad, edit it, save, close, and reopen to see the response.
- Use **Settings > Open as > Paint (editable)** to edit the picture. **Picture**, **Audio**, and **Video** open live, read-only views with compatible extensions.
- If a picture edit is rejected or altered, write `Sorry, please put my picture back` in Notepad, save, then reopen the picture.
- **Reader profiles** assigns each application a format and a Reader or Inspector role. An Inspector gets an innocent cover story.
- The tray menu contains **Settings**, **Reset story**, and **Exit**. Closing Settings leaves JAF running; Exit stops it.

Settings also controls the file's path/name, Start, Stop, Reset, and Commentary. Reset starts a fresh story while keeping archived originals and reader profiles.

## Local commentary

**Classic** uses prepared replies. **Local model** uses Ollama to generate short replies from the current behavior, mood, and recent history. Windows supplies the speech. Downloads need internet access; generation runs locally afterward.

Slow or unavailable generation uses a prepared reply.

## Saved data

Data is stored in `%LOCALAPPDATA%\JAF`. Submitted originals are kept in `story\edits`; uninstall keeps this folder and your settings.

## Build

Requires Windows x64, MSVC, CMake, .NET Framework 4.8, and the WinFsp Core and Developer components.

```cmd
powershell -NoProfile -File Build.ps1
powershell -NoProfile -File Build-Installer.ps1
```

The release package is `build\dist\JAF-0.1.0-windows-x64.zip`.

MIT license. WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos. [WinFsp repository](https://github.com/winfsp/winfsp). See [third-party notices](THIRD_PARTY_NOTICES.md).
