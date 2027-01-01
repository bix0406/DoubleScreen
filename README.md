# DoubleScreen

Use one keyboard and mouse on two Windows PCs. Push the pointer past the edge of one screen and it
appears on the other; typing follows the pointer. It runs in the tray and uses a
single TCP connection, which either PC can open.

Requires Windows 10 or 11. Nothing to install: copy `DoubleScreen.exe` to both PCs.

## Set up

Run the app on both PCs. One is the **connecting app** and the other is the **waiting app**:

| | Connecting app | Waiting app |
|---|---|---|
| **Address** | The address to connect to | none |
| **Port** | The port to connect to | The port to wait on |

Which PC has the keyboard and mouse is a separate choice: it can be either one.

Then:

1. Enter the same pairing code on both PCs. Type your own, of any length, or press **Create** for a strong one.
2. On the PC with the keyboard and mouse, pick where the other screen is.
3. Press **Save and connect** on both. The tray icon turns green when they are connected.
4. Tick **Start with Windows** if you want it always running.

## Use

- Push the pointer past the chosen edge, or press **Ctrl+Shift+F12** (can be changed), to switch. The same brings you back.
- Tray icon: grey is waiting or paused, red is a problem, green is connected, orange means the other PC is in use.
- Double-click the icon for settings. Right-click for switch, pause, start with Windows and exit.
- **Win+L** locks the PC you are using at that moment, see below. If the PC with the keyboard is locked, unlock it first to control the other.
- If the connection drops while you are on the other PC, control returns here within about 4 seconds and any
  held keys are released there.

## Copy and paste between the PCs

Copy or cut on one PC and paste on the other, in either direction. It works for text, files and folders.

- **Text** is sent as soon as you copy it (up to 16 MB). Text that a password manager marks as private is not sent.
- **Files and folders** are sent when you paste them in Explorer. A dialog on the PC where you paste shows the current file, progress, speed
  and time left, and has a Cancel button. It closes by itself when all went well and stays open if there is something to read.
- **Cut** deletes the originals after everything has arrived, like any other move. They do not go to the Recycle Bin. They stay where
  they are if you cancel, skip a file, lose the connection, or if they changed in the meantime. A file that is in use is left behind,
  and the dialog says so.
- Links (symbolic links and junctions) are left out. Pictures copied from inside a program are not shared; copy the picture file instead.
- Keep both PCs connected until the paste is finished. Files that were copied can no longer be pasted after a disconnect until it reconnects.

To turn it off, clear **Copy on one PC, paste on the other** in the settings. It needs the same version of DoubleScreen on both PCs.

## Limits set by Windows

- **Programs running as administrator** ignore input from normal programs, on either PC. If you use such programs, choose
  **Restart as administrator** in the tray menu on that PC. *Start with Windows* starts it without those rights.
- **The password screen of a locked PC** and **VMware virtual machines** need the helper, see below.
- **UAC prompts and Ctrl+Alt+Del** cannot be operated from the other PC. If a locked PC asks for Ctrl+Alt+Del first, press it there.
- After a restart, somebody has to sign in on the PC once before it can be controlled, as DoubleScreen starts with your account.
- On the PC with the waiting app, allow DoubleScreen when Windows Firewall asks.

## The helper: Win+L, a locked PC and VMware

**On the PC with the keyboard and mouse**, for Win+L: Windows handles this shortcut itself and always locks the PC with the keyboard. While
you use the other PC, DoubleScreen therefore pretends here that Ctrl is held together with Win, which is a different shortcut. Where that is not
enough, both PCs lock without the helper. With the helper there is a second safeguard: it switches on the
Windows policy against locking (`DisableLockWorkstation`) while you hold the Win key for the other PC, and puts it back half a second later.

**On the PC that is controlled**, for the password screen and VMware:

Windows accepts input to the password screen only from System, and so does the screen of a VMware virtual machine. Without the helper a
locked PC may still react at the picture, but not where the password is entered.

To install it, open the settings on that PC and press **Install helper**. Windows asks for permission once.
If input is blocked because the helper is missing there, a message appears on the PC with the keyboard. If it says **Update helper** after you replaced `DoubleScreen.exe`, press that.

This installs a Windows service from `Program Files\DoubleScreen`. It clicks and types only into VMware windows and the
password screen of a locked PC, never into UAC prompts. It accepts input only from the account that is logged on at that PC, and never listens on the network. **Remove helper** uninstalls it. Its log is
`Program Files\DoubleScreen\helper.log`.

A PC that sleeps cannot be reached. While DoubleScreen runs on the PC that is controlled, it therefore keeps that PC awake; the screen may still
turn off. Clear **Keep this PC awake** to let it sleep, or choose Pause in the tray menu. Windows still lets a PC sleep when you choose Sleep,
close the lid, or run a laptop on battery for long.

## If it does not connect

Look at the status in the **waiting app** while the connecting app is trying:

- **Waiting for the connecting app on port N**, and it never changes: nothing arrives. Check the address and port in the connecting app, and
  that Windows Firewall allows the waiting app (Windows Security > Firewall & network protection > Allow an app through firewall).
- **A connection from ... ended before DoubleScreen answered**: the connection reaches the waiting app but is cut on the way.
- **The pairing codes do not match**: the connection works. Enter the same code on both PCs.

## Security

All traffic is encrypted (AES-256) and authenticated (HMAC-SHA256) with keys derived from the pairing code. A PC without the code
cannot connect, and nobody in between can read or alter the traffic. The code is stored encrypted for your
Windows account. Anyone with the code who can reach the port can control the PC, so treat it like a password.
Any length is accepted and capitals, spaces and dashes are ignored, but a short code can be guessed by someone who can reach the
port or record the traffic. Use **Create**, or at least 16 characters, unless you trust the whole network between the PCs.

While clipboard sharing is on, the other PC receives the text you copy and can read the files you copy, but no others.

Settings and a connection log (never keystrokes, copied text or file names) are in `%APPDATA%\DoubleScreen`.

## Build and test

Open `DoubleScreen.sln` in Visual Studio 2015 or later and build, or run MSBuild on it. The program is
`DoubleScreen\bin\Release\DoubleScreen.exe`.

`DoubleScreen.Tests.exe` tests the app over simulated slow and broken connections. `--lan` checks that the waiting app accepts every address of the PC. `DoubleScreen.Tests.exe --live` tests the real
mouse and keyboard hooks; it waits until the PC is idle and then uses the pointer for a few seconds.
`DoubleScreen.Tests.exe --paste` pastes through Explorer and the real program. It uses the clipboard for about a minute and then restores it,
so let it finish. `--only TEXT` runs just the tests with that text in their name.
