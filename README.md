# PhotoMarket

Photos, videos and audio from any device in one place: collect, edit, compress and send them. Requirements and plan: [docs/SPEC.md](docs/SPEC.md).

The program's interface is in Russian, so this page gives button names in Russian with a translation.

## Download

[PhotoMarket-win-x64.zip](https://github.com/alexindacomp/photo-market/releases/latest/download/PhotoMarket-win-x64.zip), the latest version.

Unpack the archive into a folder you can write to (not `Program Files`) and run `PhotoMarket.exe`. The program is not signed with a certificate, so Windows may show a SmartScreen warning on the first run: click "More info", then "Run anyway".

## Updates

The program checks for new versions at startup and then every 6 hours. When a version is out, it shows a notice and a dot next to «Настройки» (Settings). One button in «Настройки → Обновления» (Settings → Updates) installs the update and restarts the program.

## Releasing a new version

1. Raise `Version` in [Directory.Build.props](Directory.Build.props).
2. Add a `## <version>` section to [CHANGELOG.md](CHANGELOG.md): users see it on the update page.
3. Push to `master`. GitHub Actions runs the tests, builds the program and publishes the release. Without a new version the pipeline only tests and builds.

## Running and building

You need Windows 10 2004 or later (x64) and the .NET 10 SDK. Compressing video and audio needs `ffmpeg.exe` in PATH or next to the program.

```powershell
dotnet run --project src\PhotoMarket.App
dotnet test
.\publish.ps1
```

`publish.ps1` builds the program into `artifacts\PhotoMarket` with Native AOT. It needs Visual Studio Build Tools with C++.

## Claude and ChatGPT

Open «Настройки → Claude и ChatGPT» (Settings → Claude and ChatGPT) and follow the steps. For Claude Desktop the program creates an `.mcpb` extension file, for ChatGPT it copies the command that starts the `PhotoMarket.Mcp.exe` server.

- The server is placed next to the program by `publish.ps1`. It is not there when you use `dotnet run`.
- The extension file contains a copy of the server. After updating the program, create and install the extension again.
- The server works even when the program window is closed. It can see only the sandbox and connected drives.

## Adding files

The «Добавить» (Add) page has every source in one place: files, whole folders, drag and drop, connected cards, drives and phones, a phone over Wi-Fi or Bluetooth, Google Drive and Google Photos. A folder keeps its name and subfolders and appears in the side panel under «Сендбокс» (Sandbox).

## Sharing

Select files and click «Поделиться» (Share):

- **Telegram and Viber** open with the files attached, and you choose the chat there.
- **WhatsApp** has no way to receive files from another program. The files are copied, WhatsApp or its website opens, and you press Ctrl+V in the chat.
- **Gmail** opens a message in the program itself.

Nothing is sent until you confirm it in the messenger or in the message window.

## AI models

«Настройки → AI-модели» (Settings → AI models) lists the models on your computer and the other versions of each one. «Обновить» (Update) switches to a newer version, «Откатить» (Roll back) to an older one, and a version that is not on the computer is downloaded first. The previous version stays on disk until you delete it, so switching back is instant.

| Used for | Version | Size | Runs on |
|---|---|---|---|
| Background | BiRefNet lite, default | 109 MB | Graphics card |
| Background | BiRefNet, more precise | 467 MB | Processor, about 20 seconds per photo |
| Upscaling, noise | Real-ESRGAN general x4v3, default | 4.6 MB | Graphics card |
| Upscaling, noise | Real-ESRGAN x4plus, more detail | 64 MB | Processor, minutes per photo |
| Removing objects | LaMa 2025, default | 88 MB | Processor |
| Removing objects | LaMa 2024, not compressed | 198 MB | Processor |

New versions are added to the list in [AiModels.cs](src/PhotoMarket.Core/AiModels.cs) with the address of a fixed revision and a SHA-256 hash. The input and output of a new file must be the same as those of the other versions of its kind.

## Settings

«Настройки» (Settings) in the side panel has these pages:

| Page | What is there |
|---|---|
| Google | Client file, sign-in to Gmail, Drive and Photos, setup instructions |
| «Ключи API» (API keys) | Keys for Claude and OpenAI |
| «Claude и ChatGPT» | Connecting the program to Claude Desktop and ChatGPT |
| «AI-модели» (AI models) | Downloading, updating, rolling back and deleting models |
| «Обновления» (Updates) | Checking for a new version and installing it |

Keys and Google sign-ins are stored in Windows Credential Manager.

### API keys

- **Claude API** for the «Попросить Claude» (Ask Claude) button: create a key at [platform.claude.com](https://platform.claude.com/settings/keys). This needs a build made with `publish.ps1`, because `PhotoMarket.Mcp.exe` runs the tools. The Claude Opus 5.6 model is not available to organizations with zero data retention: Anthropic keeps its requests for 30 days.
- **OpenAI API** for «Изменить по описанию» (Edit by description) in the editor and in the AI menu: create a key at [platform.openai.com](https://platform.openai.com/api-keys). OpenAI may ask you to verify your organization.

### Google

Gmail, Google Drive and Google Photos work through your own OAuth client: a JSON file that you create once in Google Cloud. It costs nothing. If Google asks for a card or offers a free trial, close that page. The same instructions, in Russian, are in «Настройки → Google».

The program sees only the files you pick in Google's own window, not your whole Drive or photo library, and it can send mail but not read it.

#### For one account

Simpler: no test users, and the sign-in does not expire every 7 days.

1. Open [Personal mode in Google Cloud](https://console.cloud.google.com/auth/overview/personal) with the account whose mail and files you need. Only this account will be able to sign in. Create the app with any name, for example PhotoMarket. If you are asked for the application type, choose Desktop app.
2. In the "OAuth client created" window click Download JSON right away: after you close it, the full file cannot be downloaded again.
3. Enable the services. On each page check that your new project is selected at the top, and click Enable:
   - mail: [Gmail API](https://console.cloud.google.com/apis/library/gmail.googleapis.com);
   - Drive: [Google Drive API](https://console.cloud.google.com/apis/library/drive.googleapis.com) and [Google Picker API](https://console.cloud.google.com/apis/library/picker.googleapis.com);
   - Photos: [Photos Picker API](https://console.cloud.google.com/apis/library/photospicker.googleapis.com).
4. In «Настройки → Google» click «Выбрать файл клиента» (Choose the client file) and pick the JSON. Then click «Войти в Gmail» (Sign in to Gmail). Drive and Photos ask for access when you add files from them.

#### For several accounts

1. [Create a project](https://console.cloud.google.com/projectcreate) and keep it selected at the top of the next pages.
2. Enable the services from step 3 above.
3. In [Google Auth Platform](https://console.cloud.google.com/auth/overview) click Get started, fill in the app name and your email, and choose the External audience.
4. In [Audience](https://console.cloud.google.com/auth/audience) add every address you will sign in with to Test users, your own too.
5. In [Clients](https://console.cloud.google.com/auth/clients) click Create client, choose Desktop app, click Create and then Download JSON.
6. Choose the file in «Настройки → Google» and sign in. Such a sign-in lasts 7 days, then you have to sign in again.

#### If something goes wrong

- **"Error 403: access_denied" in the browser.** The address is not in Test users of the same project: add it in [Audience](https://console.cloud.google.com/auth/audience) and sign in again. The JSON file does not need to be changed.
- **"client_user_mismatch" in the browser.** The client was made in Personal mode, and you are signing in with another account. Use the one that created it.
- **You are signed in, but mail or files do not work.** The service is probably not enabled: check the [list of enabled APIs](https://console.cloud.google.com/apis/dashboard), enable it and wait a few minutes.
- **The program does not accept the file.** It is a client of another type: create a new one with the Desktop app type.

Google's help: [getting started](https://support.google.com/cloud/answer/15544987), [who can sign in](https://support.google.com/cloud/answer/15549945), [clients](https://support.google.com/cloud/answer/15549257).

## Receiving over Bluetooth

Pair the Android phone with the computer once in Windows settings. Then open «Добавить → По Bluetooth» (Add → Over Bluetooth) and send files from the phone with Share. An iPhone cannot send files this way, use Wi-Fi for it.

## Good to know

- Sandbox: `PhotoMarket` in the Windows Pictures folder. The `PHOTOMARKET_SANDBOX` environment variable sets another folder.
- AI models: `%LOCALAPPDATA%\PhotoMarket\models`, `PHOTOMARKET_MODELS` sets another folder. They are downloaded on first use: 109 MB for the background, 4.6 MB for upscaling and noise reduction, 88 MB for removing objects. Tests that need a real model are skipped when it is missing.
- To test updating without GitHub, set `PHOTOMARKET_UPDATES` to the address of a JSON file in the format of GitHub's latest release.
- `PHOTOMARKET_FFMPEG` sets the path to FFmpeg.
- Wi-Fi transfer: when the QR code window opens for the first time, Windows Firewall asks about network access. If you refuse, the phone cannot connect until you allow PhotoMarket in the firewall settings.
- Error log: `%LOCALAPPDATA%\PhotoMarket\errors.log`.
- Before a release, check the `publish.ps1` build, not the debug one: Native AOT does not pass some .NET collections to the Windows API and trims the types of elements that the code reaches through `as` or `is` (this is why the tile is a separate `MediaTile` control). Such problems show up only at run time.
