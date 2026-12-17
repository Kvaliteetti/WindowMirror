# Window Mirror

![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

Mirror a region of any window onto a click-through overlay that you can place anywhere on your screen.
Initial idea for this program is to adjust positions of UI elements in games to easier to read places, but you could also use this to play a youtube video in corner of your game window (for you single monitor users).

For example in Path of Exile 2 you could show your stun bar and ability uses/cooldown icons under your character:

<img width="213" height="257" alt="WindowMirrorPoE2Example" src="https://github.com/user-attachments/assets/5c9f4336-d3ff-4d2a-8b6b-fa69f917daee" />

## What it does

Window Mirror shows a live copy of part of another window in a separate, always-on-top window of its own. It uses the Windows DWM thumbnail API: Windows itself draws a live, scaled view of the chosen region inside the copy's window. 

## Features

- Live mirror of one or more parts of a window's client area.
- Scale, change its opacity, and place it anywhere on the screen using mouse and/or numeric values in textfields.
- Every setting can be given on the command line, and **Copy command** turns the current settings into a command you can paste into a shortcut or a terminal.

Things to know:

- Only the client area of the source window can be mirrored, not its title bar or borders.

## Installation

**Requirements:** Windows 11 and the .NET 10 Desktop Runtime.

1. **Install the .NET 10 Desktop Runtime.** Download it from the [.NET 10 download page](https://dotnet.microsoft.com/download/dotnet/10.0) (choose *Desktop Runtime*, x64 for most PCs).
2. **Download `WindowMirror.exe`** from the [Releases page](https://github.com/Kvaliteetti/WindowMirror/releases).
3. **Run it.** If Windows says that .NET is required, step 1 is missing.

## Quick start

1. Open the **Source window** drop-down and choose the window you want to mirror.
2. Press **Edit Mode** to use mouse to adjust source and target region positions. Alternatively you can adjust textfield values for more precise control.
3. To save your settings for future use, press **Copy Command**. This will copy the command line run command to clipboard that you can use to start the program with current the settings. 
4. For example, you can add this to a shortcut by right clicking your desktop -> New -> Shortcut. In **Type the location of the item** field paste (Ctrl+v) the value into the field. Press **Next** and name it as you like and press **Finish**. Running this shortcut will start the WindowMirror with your saved settings.

## Changelog

**1.2:**
- "Copy command" button now uses more packed command line command to make it harder to hit 260 character limit. Holding shift while pressing the button will show the more readable format.
- --window command line option now uses program name to identify what window to mirror, instead of the window title name.
- --window command line option now waits until the program window appears. With this change you can start Window Mirror before starting a program window you want to mirror.

**1.1:**
- Support for multiple region mirroring at the same time without a need to run multiple instances of this program
- Updated layout.

**1.0:**
- Initial Release
