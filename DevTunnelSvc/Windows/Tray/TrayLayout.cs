using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Service;
using Windows.Graphics;

namespace DevTunnelSvc.Platform;

internal sealed record TrayLayout(int X, int Y, int Width, int Height, bool Maximized, double Split)
{
    internal static TrayLayout RequireValid(TrayLayout? layout) =>
        layout is { Width: > 0, Height: > 0, Split: > 0 and < 1 } ? layout : throw new InvalidDataException("Invalid window layout.");

    internal RectInt32 Fit(RectInt32 display, RectInt32 area)
    {
        // WorkArea is relative to the display. AppWindow.Position uses virtual screen coordinates.
        var left = display.X + area.X;
        var top = display.Y + area.Y;
        var width = Math.Clamp(Width, Math.Min(600, area.Width), area.Width);
        var height = Math.Clamp(Height, Math.Min(440, area.Height), area.Height);
        return new(Math.Clamp(X, left, left + area.Width - width), Math.Clamp(Y, top, top + area.Height - height), width, height);
    }
}

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TrayLayout))]
internal sealed partial class TrayLayoutJson : JsonSerializerContext;

// A separate desktop has its own user directory, never the SCM worker's data or the replaceable app bundle.
internal sealed class TrayLayoutFile(string? directory, Action<string> log)
{
    private readonly string? path = directory is null ? null : Path.Combine(directory, "manage-window.json");
    private TrayLayout? memory;

    internal TrayLayout? Read()
    {
        if (path is null) return memory;
        try
        {
            StateFile.EnsureDirectory(directory!);
            var value = StateFile.ReadPrivateJson(path, TrayLayoutJson.Default.TrayLayout, 4096,
                "Invalid window settings permissions.", "Window settings exceed the storage limit.");
            return TrayLayout.RequireValid(value);
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception ex) when (IsSettingsFailure(ex))
        {
            log($"Reading Manage window settings failed: {AppLog.ErrorCode(ex)}");
            return null;
        }
    }

    internal void Save(TrayLayout value)
    {
        if (path is null) { memory = value; return; }
        try
        {
            StateFile.EnsureDirectory(directory!);
            StateFile.RejectLink(path);
            // Different desktop sessions can close at the same time.
            StateFile.WriteAtomically(path, JsonSerializer.SerializeToUtf8Bytes(value, TrayLayoutJson.Default.TrayLayout), $"{path}.{Guid.NewGuid():N}.pending");
        }
        catch (Exception ex) when (IsSettingsFailure(ex))
        {
            log($"Saving Manage window settings failed: {AppLog.ErrorCode(ex)}");
        }
    }

    private static bool IsSettingsFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException;
}
