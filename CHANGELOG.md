# Changelog

The section with the version number becomes the release description and is shown in the program's update window.

## 1.2.1

- Fixed the program closing while photos are scrolled or clicked, most often right after the start or in a large folder. 1.1.1 made this rarer but did not remove the cause.
- An unexpected error no longer closes the program in most cases: it shows a message, goes on working and writes the details to `%LOCALAPPDATA%\PhotoMarket\errors.log`.

## 1.2.0

- A new "Settings" item in the side panel with pages for Google, API keys, Claude and ChatGPT, AI models and updates. They replace the separate windows, and a download goes on while another page is open.
- The Google page has step-by-step instructions with links to every page you need in Google Cloud, and answers to common errors.
- A simpler way to set up Google for one account: no test users and no repeated sign-in every 7 days.
- When a key or Google access is missing in the middle of a task, only what is needed is asked for, and the task goes on by itself.
- The sign-in to Gmail can be cancelled.
- Choosing another client file asks to sign in again instead of failing with the old sign-in.
- The version of the program is shown in the title bar.

## 1.1.2

- The Google setup steps now include adding your address to Test users, and the sign-in explains the error 403.

## 1.1.1

- The program no longer closes by itself when the sandbox has many photos.
- Thumbnails that are scrolled off the screen free their memory at once.

## 1.1.0

- Whole folders can be added to the sandbox, by choosing or dragging them. They keep their name and subfolders and are listed in the side panel.
- A new "Add" page with every source in one place: files, folders, cards, drives, phones, Google Drive and Google Photos.
- A new Share window: Telegram, Viber, WhatsApp, Gmail, a phone, the clipboard and the system menu.
- A double click on a photo opens the program's own editor.
- New editor: auto enhance, exposure, highlights, shadows, vignette, tint, sharpness, straightening, filters, pen, marker, shapes, zoom, undo and redo, comparison with the original.
- AI tools inside the editor: blur, remove or replace the background, remove objects with a brush, upscale, reduce noise, edit by description.
- A new "AI models" window: the list of downloaded models, updating to another version, rolling back and deleting.
- The program no longer closes when a screen reader selects an item at the bottom of the side panel.
- New look with the program's own colors and icons.

## 1.0.1

- The program has its own icon.
- Updates work without a GitHub token: the repository is now public. A token saved by version 1.0.0 is removed from Windows Credential Manager.
- The documentation and release notes are now in English.

## 1.0.0

First release.

- SD cards, USB drives and phones appear in the program on their own.
- One sandbox for photos, video and audio, with no duplicates on import.
- Compression of photos, video and audio that leaves the originals unchanged.
- Photo editor: crop, rotation, light, color, text.
- Background removal, upscaling and noise reduction on your computer.
- Control from Claude Desktop and ChatGPT, requests to Claude and editing by description with OpenAI using an API key.
- Sending with Share, the clipboard, drag and drop, and Gmail.
- Receiving files from a phone over Wi-Fi and Bluetooth.
- A check for new versions at startup and updating from inside the program.
