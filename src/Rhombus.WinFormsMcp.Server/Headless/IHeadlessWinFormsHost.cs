using System.Text.Json;

namespace Rhombus.WinFormsMcp.Server.Headless;

interface IHeadlessWinFormsHost : IDisposable {
    Task<Dictionary<string, object?>> OpenFormAsync(
        string assemblyPath,
        string? formTypeName,
        string? workingDirectory,
        JsonElement? constructorArgs,
        bool invokeLoad,
        bool showOffscreen,
        bool debugMode,
        string? devProfile,
        bool offlineMode);

    Task<Dictionary<string, object?>> CloseFormAsync(string sessionId);

    Task<Dictionary<string, object?>> GetControlsAsync(string sessionId, int depth);

    Task<Dictionary<string, object?>> GetGridDataAsync(
        string sessionId,
        string? gridName,
        int startRow,
        int rowCount,
        JsonElement? columns);

    Task<Dictionary<string, object?>> SetGridCellAsync(
        string sessionId,
        string? gridName,
        int row,
        JsonElement column,
        JsonElement value);

    Task<Dictionary<string, object?>> InvokeMethodAsync(
        string sessionId,
        string methodName,
        JsonElement? args);

    Task<Dictionary<string, object?>> GetControlValueAsync(string sessionId, string controlName);

    Task<Dictionary<string, object?>> SetControlValueAsync(
        string sessionId,
        string controlName,
        JsonElement value);

    Task<Dictionary<string, object?>> GetEventsAsync(
        string sessionId,
        long afterSequence,
        int maxEvents);
}
