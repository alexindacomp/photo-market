using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using Windows.System;

namespace PhotoMarket.Core;

public enum Messenger { Telegram, WhatsApp, Viber }

public enum SendOutcome
{
    /// <summary>The messenger got the files and asks for a chat.</summary>
    Opened,
    /// <summary>The messenger cannot take files from other programs, so the user pastes them from the clipboard.</summary>
    PasteNeeded,
}

/// <summary>Passes files to messengers installed on the computer. The user always picks the chat in the messenger.</summary>
public sealed class Messengers
{
    private const int MaxCommandLine = 30_000; // Windows allows 32 767 characters together with the program path.

    private readonly Func<Messenger, string?> _locate;
    private readonly Action<ProcessStartInfo> _start;

    public Messengers() : this(Locate, info => Process.Start(info)?.Dispose()) { }

    internal Messengers(Func<Messenger, string?> locate, Action<ProcessStartInfo> start)
    {
        _locate = locate;
        _start = start;
    }

    public async Task<bool> IsInstalledAsync(Messenger messenger) => _locate(messenger) is not null
        || await Launcher.QueryUriSupportAsync(new Uri(SchemeOf(messenger) + "://"), LaunchQuerySupportType.Uri) == LaunchQuerySupportStatus.Available;

    /// <summary>Passes the files, or puts them on the clipboard and opens the messenger if it does not accept files.</summary>
    /// <param name="copy">Puts the files on the clipboard.</param>
    public async Task<SendOutcome> SendAsync(Messenger messenger, IReadOnlyList<string> files, Func<Task> copy)
    {
        try
        {
            if (_locate(messenger) is { } program && CreateCommand(messenger, program, files) is { } command)
            {
                _start(command);
                return SendOutcome.Opened;
            }
            await copy();
            _start(new ProcessStartInfo(await IsInstalledAsync(messenger) ? SchemeOf(messenger) + "://" : WebAddress(messenger)) { UseShellExecute = true });
            return SendOutcome.PasteNeeded;
        }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException)
        {
            throw new ServiceException($"Не удалось открыть {messenger}. {ex.Message}", ex);
        }
    }

    /// <summary>Returns null if the messenger does not take files from the command line or there are too many of them.</summary>
    internal static ProcessStartInfo? CreateCommand(Messenger messenger, string program, IReadOnlyList<string> files)
    {
        // Telegram treats everything after -sendpath as files. ShareFiles is what Viber itself puts into the "Send to" menu.
        var verb = messenger switch { Messenger.Telegram => "-sendpath", Messenger.Viber => "ShareFiles", _ => null };
        if (verb is null || files.Sum(f => f.Length + 3) > MaxCommandLine)
            return null;
        return new ProcessStartInfo(program, [verb, .. files]) { WorkingDirectory = Path.GetDirectoryName(program) };
    }

    /// <summary>Finds the program by the link type it registered, for example tg://.</summary>
    private static string? Locate(Messenger messenger)
    {
        if (messenger == Messenger.WhatsApp)
            return null;
        using var key = Registry.ClassesRoot.OpenSubKey($@"{SchemeOf(messenger)}\shell\open\command");
        return ProgramFrom(key?.GetValue(null) as string) is { } path && File.Exists(path) ? path : null;
    }

    /// <summary>Takes the program path out of a command like <c>"C:\…\Viber.exe" "%1"</c>.</summary>
    internal static string? ProgramFrom(string? command)
    {
        command = command?.Trim() ?? "";
        var path = command.StartsWith('"') ? command[1..].Split('"')[0] : command.Split(' ')[0];
        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private static string SchemeOf(Messenger messenger) => messenger switch
    {
        Messenger.Telegram => "tg",
        Messenger.Viber => "viber",
        _ => "whatsapp",
    };

    private static string WebAddress(Messenger messenger) => messenger switch
    {
        Messenger.Telegram => "https://web.telegram.org/",
        Messenger.WhatsApp => "https://web.whatsapp.com/",
        _ => "https://www.viber.com/download/",
    };
}
