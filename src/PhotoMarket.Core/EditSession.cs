namespace PhotoMarket.Core;

/// <summary>A version of the photo that edits are applied to: the file itself or the result of an AI tool.</summary>
/// <param name="RawPath">Uncompressed pixels in a temporary file. null means the photo itself.</param>
public sealed record EditBase(PixelImage Preview, int Width, int Height, string? RawPath = null, SubjectMask? Subject = null);

public sealed record EditState(EditBase Base, PhotoEdit Edit);

/// <summary>Editing of one photo: the current state, undo and redo, AI tools and saving.</summary>
public sealed class EditSession : IAsyncDisposable
{
    private const int MaxSteps = 100;
    private static readonly TimeSpan MergeWindow = TimeSpan.FromSeconds(1);

    private readonly Sandbox _sandbox;
    private readonly int _previewSide;
    private EditState _initial;
    private readonly List<EditState> _steps;
    private readonly List<string> _files = [];
    private int _index;
    private string? _lastKey;
    private DateTime _lastTime;

    private EditSession(Sandbox sandbox, MediaItem item, EditBase original, int previewSide)
    {
        _sandbox = sandbox;
        _previewSide = previewSide;
        Item = item;
        _initial = new EditState(original, new PhotoEdit());
        _steps = [_initial];
    }

    public MediaItem Item { get; }
    public EditState Current => _steps[_index];
    public PhotoEdit Edit => Current.Edit;
    public PixelImage Original => _initial.Base.Preview;
    public bool CanUndo => _index > 0;
    public bool CanRedo => _index < _steps.Count - 1;
    public bool IsChanged => !ReferenceEquals(Current.Base, _initial.Base) || Edit != _initial.Edit;

    /// <summary>The size of the copy in pixels.</summary>
    public (int Width, int Height) ResultSize
    {
        get
        {
            var (width, height) = Edit.SwapsSides ? (Current.Base.Height, Current.Base.Width) : (Current.Base.Width, Current.Base.Height);
            return (Math.Max(1, (int)Math.Round(width * Edit.Crop.Width)), Math.Max(1, (int)Math.Round(height * Edit.Crop.Height)));
        }
    }

    public static async Task<EditSession> OpenAsync(Sandbox sandbox, MediaItem item, int previewSide, CancellationToken ct = default) =>
        await Task.Run(async () =>
        {
            var preview = await PhotoCodec.DecodeAsync(item.Path, previewSide, ct);
            var (width, height) = await PhotoCodec.ReadSizeAsync(item.Path, ct);
            return new EditSession(sandbox, item, new EditBase(preview, width, height), previewSide);
        }, ct);

    /// <summary>Adds a step to the history.</summary>
    /// <param name="key">Changes with the same key that follow each other closely become one step, for example while a slider moves.</param>
    public void Commit(PhotoEdit edit, string? key = null)
    {
        if (edit == Edit)
            return;
        Push(Current with { Edit = edit }, key);
    }

    public void Undo() => Go(-1);

    public void Redo() => Go(1);

    /// <summary>Returns to the original photo. This is a step too, so it can be undone.</summary>
    public void Reset()
    {
        if (IsChanged)
            Push(_initial, null);
    }

    /// <summary>Opens the current version of the photo at full size, without the edits.</summary>
    public Task<PixelImage> OpenBaseAsync(CancellationToken ct = default) => OpenAsync(Current.Base, ct);

    /// <summary>Changes the pixels themselves, for example with an AI tool. The other edits stay and are applied on top.</summary>
    /// <param name="redrawn">The subject may have moved, so the background edit is dropped together with the old mask.</param>
    public async Task ApplyAsync(
        Func<PixelImage, CancellationToken, Task<PixelImage>> change, bool redrawn = false, CancellationToken ct = default)
    {
        var state = Current;
        var next = await Task.Run(async () =>
        {
            var result = await change(await OpenAsync(state.Base, ct), ct);
            var path = _sandbox.NewTempPath();
            lock (_files)
                _files.Add(path);
            await File.WriteAllBytesAsync(path, result.Pixels, ct);
            return new EditBase(result.Shrink(_previewSide), result.Width, result.Height, path, redrawn ? null : state.Base.Subject);
        }, ct);
        Push(new EditState(next, redrawn ? state.Edit with { Background = null } : state.Edit), null);
    }

    /// <summary>Remembers where the subject is, so that the background can be changed without running the model again.</summary>
    public void SetSubject(SubjectMask subject)
    {
        var (before, after) = (Current.Base, Current.Base with { Subject = subject });
        for (var i = 0; i < _steps.Count; i++)
            _steps[i] = Replace(_steps[i]);
        _initial = Replace(_initial);

        EditState Replace(EditState state) => ReferenceEquals(state.Base, before) ? state with { Base = after } : state;
    }

    public Task<string> SaveAsync(Func<PhotoCaption, double, Task<PixelImage>> renderCaption, CancellationToken ct = default)
    {
        var state = Current;
        return PhotoEditor.SaveAsync(_sandbox, Item, () => OpenAsync(state.Base, ct), state.Base.Subject, state.Edit, renderCaption, ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var file in _files)
            await Sandbox.DeleteTempAsync(file);
    }

    private async Task<PixelImage> OpenAsync(EditBase source, CancellationToken ct) => source.RawPath is { } path
        ? new PixelImage(source.Width, source.Height, await File.ReadAllBytesAsync(path, ct))
        : await PhotoCodec.DecodeAsync(Item.Path, null, ct);

    private void Push(EditState state, string? key)
    {
        var merge = key is not null && key == _lastKey && DateTime.UtcNow - _lastTime < MergeWindow && CanUndo && !CanRedo;
        (_lastKey, _lastTime) = (key, DateTime.UtcNow);
        if (merge)
        {
            _steps[_index] = state;
            return;
        }
        _steps.RemoveRange(_index + 1, _steps.Count - _index - 1);
        _steps.Add(state);
        if (_steps.Count > MaxSteps)
            _steps.RemoveAt(0);
        _index = _steps.Count - 1;
    }

    private void Go(int step)
    {
        _index = Math.Clamp(_index + step, 0, _steps.Count - 1);
        _lastKey = null;
    }
}

/// <summary>Draws a preview of a state. Remembers the intermediate pictures, so that moving a slider repeats only the last stage.</summary>
public sealed class PreviewRenderer
{
    private (PixelImage Source, SubjectMask? Subject, BackgroundEdit? Background) _backgroundKey;
    private (PixelImage Source, int Turns, bool Mirrored, double Straighten) _turnKey;
    private PixelImage? _withBackground;
    private PixelImage? _turned;

    /// <summary>Renders the whole photo without cropping, lines and text: the interface shows them on top.</summary>
    public PixelImage Render(EditState state, byte[]? buffer = null)
    {
        var (source, edit) = (state.Base.Preview, state.Edit);
        var backgroundKey = (source, state.Base.Subject, edit.Background);
        if (_withBackground is null || backgroundKey != _backgroundKey)
        {
            _withBackground = state.Base.Subject is { } subject && edit.Background is { } background
                ? PhotoBackground.Apply(source, subject, background) : source;
            _backgroundKey = backgroundKey;
        }
        var turnKey = (_withBackground, edit.QuarterTurns, edit.Mirrored, edit.Straighten);
        if (_turned is null || turnKey != _turnKey)
        {
            _turned = PhotoEditor.Transform(_withBackground, edit, CropRect.Full);
            _turnKey = turnKey;
        }
        if (buffer is null || buffer.Length != _turned.Pixels.Length)
            buffer = new byte[_turned.Pixels.Length];
        PhotoEditor.Adjust(_turned, buffer, edit, edit.Crop);
        return new PixelImage(_turned.Width, _turned.Height, buffer);
    }
}
