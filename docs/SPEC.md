# PhotoMarket: short specification

A Windows program that collects photos, video and audio from any device in one place and lets you quickly compress, edit and send them.

## Principles

- Source files on a device are never changed or deleted. Import always copies.
- Processing creates a new file, the original stays in the sandbox.
- The interface never blocks: copying, compression and previews run in the background and can be cancelled.
- Files do not go to the network without an explicit user action. On its own the program contacts only GitHub, to find out about a new version.
- Compressed and edited copies keep the date a photo was taken, but the coordinates are removed.

## Stack

| Part | Solution |
|---|---|
| Language and platform | C#, .NET 10, Windows 10 2004 and later, x64 |
| Interface | WinUI 3 (Windows App SDK 2.x), MVVM |
| Photos | Windows Imaging Component; HEIC and RAW through Windows codecs |
| Video and audio | FFmpeg as a separate process |
| Phones over USB | Windows.Devices.Portable (MTP and PTP) |
| Wi-Fi transfer | A small built-in HTTP server that runs only during a transfer, QR code made with QRCoder |
| AI tools | ONNX Runtime with DirectML: the graphics card, or the processor if the card is not enough. BiRefNet (MIT), Real-ESRGAN (BSD) and LaMa (Apache 2.0) models |
| MCP server | A separate console program on the official C# SDK, connected through stdio |
| Claude API | Direct HTTP requests: the official C# SDK does not work in a Native AOT build. The assistant gets its tools from the same MCP server |
| OpenAI API and Google APIs (Gmail, Drive, Photos Picker) | Direct HTTP requests without extra libraries |
| Bluetooth | RFCOMM from Windows and a built-in receiver for the OBEX Object Push protocol |
| Keys and mail sign-in | Windows Credential Manager |
| Updates | GitHub releases; files are replaced by moving them, without a separate installer |
| Build and release | GitHub Actions |
| Sandbox | A plain folder without a separate database; duplicates are found by size and hash. SQLite will be needed when tags and history appear |

## Structure

- `src/PhotoMarket.Core`: logic without the interface (sandbox, devices, compression).
- `src/PhotoMarket.App`: window, pages, sending files.
- `src/PhotoMarket.Mcp`: the MCP server that Claude and ChatGPT control.
- `tests/PhotoMarket.Core.Tests`: automated tests of the core.

## Stage 1: sandbox, drives, compression, sending

1. **Devices.** An SD card or USB drive appears in the side panel on its own, without a manual refresh, and disappears when removed.
   - Done when: no more than 2 seconds pass between connecting a device and seeing it in the list.
2. **Browsing.** A list of media files on a device or in the sandbox with previews and an "All / Photos / Video / Audio" filter.
   - Done when: a folder with 1000 files opens without freezing the window.
3. **Sandbox.** The `PhotoMarket` folder in Windows Pictures. Import from a device, by dragging from File Explorer and by choosing files.
   - Done when: importing the same file again does not create a duplicate, and a file with the same name but different content is not overwritten.
4. **Compression.** Photos: quality and maximum side. Video and audio: three levels. The size is shown before and after.
   - Done when: the original is unchanged, and if the result is not smaller than the source, it is not saved and the user is told so.
5. **Sending.** The system Share menu, copying files to the clipboard, dragging from the program into a messenger or mail window.
   - Done when: a file can be pasted with Ctrl+V and dragged to File Explorer.

## Stage 2: photo editor, phones over USB, Wi-Fi

1. **Photo editor.** Free crop and crop by aspect ratio, 90° rotation, flip, brightness, contrast, saturation, warmth, one text label.
   - Done when: the full-size copy matches the preview and the original is unchanged.
2. **Phones over USB.** A phone or camera appears in the device list, and its camera folder is read first. Files are imported the same way as from a card.
   - Done when: pictures on an unlocked phone are visible without installing anything on it.
3. **Wi-Fi.** A window with a QR code opens a page on the phone where you can send files to the sandbox and download the ones selected on the computer.
   - Done when: the server returns nothing without the key from the QR code, and the address stops working after the window is closed.

## Stage 3: MCP server and local AI tools

1. **AI tools.** Background removal, 2x and 4x upscaling, noise reduction with three levels. All of it runs on the computer.
   - Done when: the original is unchanged, the window does not freeze, and a model is downloaded only after consent and checked by its hash.
2. **MCP server.** Claude and ChatGPT can list files, look at photos, import from drives, edit, compress and call the AI tools.
   - Done when: the server can reach only the sandbox and connected drives, and cannot be used to delete or overwrite a file.
3. **Connection.** The "Claude and ChatGPT" window creates an extension file for Claude Desktop and shows the command for ChatGPT.
   - Done when: no API key is needed, and files created from the chat appear in the open window on their own.

## Stage 4: Claude API, OpenAI API, Gmail, Bluetooth

1. **Ask Claude.** A request in plain words about the selected files or the whole sandbox. Claude calls the program's tools itself, and you can follow up in the same window.
   - Done when: the assistant can reach exactly what the MCP server can and nothing more, and closing the window stops a request.
2. **Edit by description.** OpenAI redraws one photo from a text description.
   - Done when: the result is saved as a separate copy with the proportions of the source, and the file name and coordinates are not sent to OpenAI.
3. **Gmail.** A message with the selected files straight from the program, up to 25 MB of attachments.
   - Done when: a message is sent only by the Send button, and the program asks Google only for permission to send.
4. **Bluetooth.** An Android phone sends files with Share and they land in the sandbox.
   - Done when: files are accepted only while the window is open and only from paired devices, and other file types are rejected.
5. **Keys and mail.** One window for keys and the Google sign-in.
   - Done when: keys do not end up in the program's files and can be deleted with one button.

## Stage 5: folders, clouds, messengers, full editor, design

1. **Folders.** Whole folders are added from a picker or by dragging, a card or USB drive can be added in one click. A folder keeps its name and its subfolders in the sandbox and is listed under it in the side panel.
   - Done when: adding the same folder again creates no duplicates, and there is a check for free space before copying.
2. **One place for sources.** The «Добавить» (Add) page holds every way to add files: files, folders, drag and drop, connected devices, a phone over Wi-Fi or Bluetooth, Google Drive, Google Photos. An empty sandbox shows the same page.
3. **Google Drive and Google Photos.** The choice is made in Google's own windows in the browser, the program gets only the files that were picked.
   - Done when: Drive access is requested with the `drive.file` scope and nothing is stored, Photos access uses the Picker API, and the access token is sent only to Google hosts.
4. **Sending.** The «Поделиться» (Share) window has Telegram, WhatsApp, Viber, Gmail, a phone, the clipboard and the system menu.
   - Telegram: `Telegram.exe -sendpath <files>`, Telegram itself asks for the chat.
   - Viber: `Viber.exe ShareFiles <files>`, the same command as its item in the Windows "Send to" menu.
   - WhatsApp has no such command: the files are put on the clipboard, WhatsApp or WhatsApp Web opens, and the program tells the user to press Ctrl+V.
   - Done when: nothing is sent until the user picks a chat in the messenger.
5. **Editor.** Double-clicking a photo opens the program's editor. Its tools follow the Windows Photos editor:
   - Crop: free and by aspect ratio, straighten, rotate, flip.
   - Light and color: auto enhance with intensity, brightness, exposure, contrast, highlights, shadows, vignette, saturation, warmth, tint, sharpness.
   - Filters with intensity, pen, highlighter, lines and shapes, eraser, text.
   - AI: blur, remove or replace the background, remove objects, upscale, reduce noise, edit by description.
   - Undo, redo, zoom, comparison with the original.
   - Done when: the saved copy matches the preview, and AI results can be undone like any other edit.
6. **AI models.** A page lists the downloaded models and the other versions of each one, and the user can move to a newer or an older version.
   - Done when: the page and the MCP server use the same version, a version is checked by its hash, and the previous one stays on disk until it is deleted.
7. **Settings.** One item in the side panel with pages: Google, API keys, Claude and ChatGPT, AI models, updates.
   - Done when: Google can be set up by following the page alone, and a task that needs a key asks only for that key.
8. **Design.** Own colors, icons and gradient in the light and dark themes.

Relight and Restyle from Windows Photos are not included: they need models that Microsoft ships only inside Windows. Edit by description covers similar requests.

## Versions and updates

1. **Version.** Set in one place, visible in the title bar, in the file properties and in the release.
2. **Pipeline.** Tests and a build on every change, a release when `master` gets a new version.
   - Done when: there is no release if a test fails or the version is not described in the changelog.
3. **Update.** A check at startup and every 6 hours, a notice, installation with one button and a restart.
   - Done when: the archive is verified by its checksum, the previous version stays if anything fails, and other files in the program's folder are kept.

## Known limitations

- The interface is only in Russian.
- The program is not signed with a certificate, so Windows may show a warning on the first run.
- Wi-Fi transfer uses HTTP without encryption: it is meant for your own network, not a public one.
- Files cannot be sent, compressed or edited directly on a phone, they have to be added to the sandbox first.
- Bluetooth is slow and does not work with an iPhone, so it is not the main channel.
- WhatsApp accepts files only through the clipboard: it has no command for receiving them from another program.
- The system Share menu shows only the apps that support it. For the others there are the clipboard and drag and drop.
- Background removal needs a lot of memory: about 9 GB including the page file on a graphics card, or 7 GB on a processor. If there is not enough, the program says so.
- LaMa, the full BiRefNet and Real-ESRGAN x4plus do not run on a graphics card through DirectML, so they use the processor and are slower.
- Files on a phone connected over USB are not available through MCP, they have to be added to the sandbox first.
- Claude does not generate images: it analyzes photos and calls the program's tools.
- "Ask Claude" and "Edit by description" need a paid API key. Without a key, Claude and ChatGPT control the program from their own clients through MCP. Background removal, upscaling and noise reduction work without a key.
- If Claude's safety filter declines a request, the API may repeat it on another Claude model by itself.
- Gmail, Google Drive and Google Photos need your own Google OAuth client. A client made in Personal mode works only for the account that created it. A client in Testing mode works for test users, and a sign-in lasts 7 days.
