# Wifi Send

Send files from your Windows PC to your phone (and back) by scanning a QR code. No phone app, no cables, no cloud. Files go straight across your own Wi-Fi.

1. Right-click a file and choose **Wifi send**.
2. Scan the QR code that pops up with your phone's camera.
3. Tap **Download**.

## Features

- Right-click one file, several files, or a whole folder (folders are sent as a .zip).
- **Phone to PC:** right-click the desktop and choose **Wifi receive from phone**, then pick files on your phone. They land in that folder.
- Works with any phone that has a camera and a browser (iPhone or Android).
- Resumable downloads, progress bars for uploads, dark mode on the phone page.
- Closes itself after 15 minutes with nothing happening.

## Install

Requires Windows 10 or 11. Nothing else to install.

1. [Download the zip](https://github.com/W00Dface222/wifi-send/archive/refs/heads/main.zip) and unzip it.
2. Double-click `Install.cmd`.
3. Click **Yes** when Windows asks to add the firewall rule.

`Install.cmd` builds the program from the included source (`WifiSend.cs`) using the C# compiler that ships with Windows, so there is no pre-built .exe to trust. You can read every line of what runs.

On Windows 11 the menu items are under **Show more options** (or Shift + right-click).

To remove it, run `Uninstall.cmd`.

## How it works

Wifi Send starts a small temporary web server on your PC and shows a QR code with its address. The address is short enough to type if you can't scan, for example `192.168.1.20/48213`. Your phone opens that page and downloads the file directly from the PC.

- Each share uses a new random 5-digit code. A device that tries 10 wrong codes is blocked until the window closes, so the code can't be guessed.
- The program only answers devices on your local network, and the firewall rule is limited to your local subnet.
- Nothing is uploaded to the internet.
- The server stops when you close the window.

## Troubleshooting

- **Phone can't connect:** make sure it is on the same Wi-Fi as the PC, not mobile data. If the PC has several networks (VPN, virtual machines), pick another address from the **Network address** list in the window and scan again.
- **Guest or public Wi-Fi:** many of these block devices from talking to each other, so the transfer won't work there.

## Licence

[MIT](LICENSE)
