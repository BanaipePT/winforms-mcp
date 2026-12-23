using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

using Microsoft.Extensions.Logging;

namespace Rhombus.WinFormsMcp.Server.Headless;

class HeadlessWinFormsHost : IHeadlessWinFormsHost {
    private readonly ILogger<HeadlessWinFormsHost> _logger;
    private readonly HeadlessStaThread _staThread = new();
    private readonly ConcurrentDictionary<string, HeadlessFormSession> _sessions = new();

    public HeadlessWinFormsHost(ILogger<HeadlessWinFormsHost> logger) {
        _logger = logger;
    }

    public Task<Dictionary<string, object?>> OpenFormAsync(
        string assemblyPath,
        string? formTypeName,
        string? workingDirectory,
        JsonElement? constructorArgs,
        bool invokeLoad,
        bool showOffscreen,
        bool debugMode,
        string? devProfile,
        bool offlineMode) {
        return _staThread.InvokeAsync(() => {
            assemblyPath = Path.GetFullPath(assemblyPath);
            if (!File.Exists(assemblyPath))
                throw new FileNotFoundException("Target assembly not found.", assemblyPath);

            var previousDirectory = Environment.CurrentDirectory;
            workingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetDirectoryName(assemblyPath)
                : Path.GetFullPath(workingDirectory);

            if (!string.IsNullOrWhiteSpace(workingDirectory))
                Environment.CurrentDirectory = workingDirectory!;
            if (!string.IsNullOrWhiteSpace(workingDirectory))
                AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", workingDirectory! + Path.DirectorySeparatorChar);
            AppContext.SetData("WINFORMS_MCP_HEADLESS", true);

            try {
                var loadContext = new HeadlessAssemblyLoadContext(assemblyPath);
                var assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
                if (debugMode) {
                    ConfigureDebugRuntime(assembly, loadContext, devProfile, offlineMode);
                } else {
                    // Non-debug online/headless flows still require Program.ServiceProvider
                    // for forms that resolve services (e.g., AuditSender in DB contexts).
                    EnsureProgramServiceProvider(assembly, loadContext);
                }

                var formType = ResolveFormType(assembly, formTypeName);
                var form = (Form)CreateInstance(formType, constructorArgs);

                var session = new HeadlessFormSession(
                    Guid.NewGuid().ToString("N"),
                    assemblyPath,
                    workingDirectory,
                    formType.FullName ?? formType.Name,
                    form,
                    loadContext);

                _sessions[session.SessionId] = session;
                session.StartModalDialogWatcher();

                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-32000, -32000);

                SubscribeControlTree(session, form);
                form.CreateControl();

                if (showOffscreen)
                    form.Show(_staThread.OwnerForm);
                else if (invokeLoad) {
                    // Some forms call BeginInvoke during Load and require a created handle.
                    _ = form.Handle;
                    InvokeProtectedFormLoad(form);
                }

                session.Record("form_opened", form.Name, new Dictionary<string, object?> {
                    ["formType"] = session.FormTypeName,
                    ["assemblyPath"] = assemblyPath,
                    ["workingDirectory"] = workingDirectory
                });

                return new Dictionary<string, object?> {
                    ["success"] = true,
                    ["sessionId"] = session.SessionId,
                    ["formType"] = session.FormTypeName,
                    ["formName"] = form.Name,
                    ["text"] = form.Text,
                    ["controlCount"] = CountControls(form),
                    ["workingDirectory"] = workingDirectory,
                    ["runtime"] = Environment.Version.ToString()
                };
            }
            catch {
                Environment.CurrentDirectory = previousDirectory;
                throw;
            }
        });
    }

    public Task<Dictionary<string, object?>> CloseFormAsync(string sessionId) {
        return _staThread.InvokeAsync(() => {
            var session = GetSession(sessionId);
            _sessions.TryRemove(sessionId, out _);
            session.StopModalDialogWatcher();
            session.Form.Close();
            session.Form.Dispose();
            session.LoadContext.Unload();

            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId
            };
        });
    }

    public Task<Dictionary<string, object?>> GetControlsAsync(string sessionId, int depth) {
        return _staThread.InvokeAsync(() => {
            var session = GetSession(sessionId);
            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["controls"] = BuildControlTree(session.Form, depth)
            };
        });
    }

    public Task<Dictionary<string, object?>> GetGridDataAsync(
        string sessionId,
        string? gridName,
        int startRow,
        int rowCount,
        JsonElement? columns) {
        return _staThread.InvokeAsync(() => {
            var session = GetSession(sessionId);
            var grid = ResolveGrid(session.Form, gridName);
            var selectedColumns = ResolveColumns(grid, columns);
            var rows = new List<Dictionary<string, object?>>();
            var endRow = Math.Min(Math.Max(startRow, 0) + Math.Max(rowCount, 0), grid.Rows.Count);

            for (var rowIndex = Math.Max(startRow, 0); rowIndex < endRow; rowIndex++) {
                var row = grid.Rows[rowIndex];
                if (row.IsNewRow)
                    continue;

                var cells = new List<Dictionary<string, object?>>();
                foreach (var column in selectedColumns) {
                    var cell = row.Cells[column.Index];
                    cells.Add(new Dictionary<string, object?> {
                        ["columnIndex"] = column.Index,
                        ["columnName"] = column.Name,
                        ["headerText"] = column.HeaderText,
                        ["value"] = ToSerializable(cell.Value),
                        ["formattedValue"] = SafeString(() => cell.FormattedValue),
                        ["valueType"] = cell.ValueType?.FullName ?? column.ValueType?.FullName
                    });
                }

                rows.Add(new Dictionary<string, object?> {
                    ["rowIndex"] = rowIndex,
                    ["cells"] = cells
                });
            }

            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["gridName"] = grid.Name,
                ["rowCount"] = grid.Rows.Cast<DataGridViewRow>().Count(r => !r.IsNewRow),
                ["columnCount"] = grid.Columns.Count,
                ["columns"] = grid.Columns.Cast<DataGridViewColumn>()
                    .Select(c => new Dictionary<string, object?> {
                        ["index"] = c.Index,
                        ["name"] = c.Name,
                        ["headerText"] = c.HeaderText,
                        ["dataPropertyName"] = c.DataPropertyName,
                        ["valueType"] = c.ValueType?.FullName,
                        ["visible"] = c.Visible,
                        ["readOnly"] = c.ReadOnly,
                        ["displayIndex"] = c.DisplayIndex
                    })
                    .ToList(),
                ["rows"] = rows
            };
        });
    }

    public Task<Dictionary<string, object?>> SetGridCellAsync(
        string sessionId,
        string? gridName,
        int row,
        JsonElement column,
        JsonElement value) {
        return _staThread.InvokeAsync(() => {
            var session = GetSession(sessionId);
            var grid = ResolveGrid(session.Form, gridName);
            var gridColumn = ResolveColumn(grid, column);

            if (row < 0 || row >= grid.Rows.Count)
                throw new ArgumentOutOfRangeException(nameof(row), $"Row {row} is out of range.");
            if (grid.Rows[row].IsNewRow)
                throw new ArgumentOutOfRangeException(nameof(row), "Cannot set values on the new-row placeholder.");

            var cell = grid.Rows[row].Cells[gridColumn.Index];
            var previousValue = cell.Value;
            var previousFormatted = SafeString(() => cell.FormattedValue);
            var convertedValue = ConvertCellValue(cell, gridColumn, value);

            var canUseCurrentCell = cell.Visible
                && gridColumn.Visible
                && grid.Rows[row].Visible;

            if (canUseCurrentCell)
                grid.CurrentCell = cell;

            grid.EndEdit();
            cell.Value = convertedValue;
            if (canUseCurrentCell && !cell.ReadOnly && !gridColumn.ReadOnly && !grid.ReadOnly) {
                grid.NotifyCurrentCellDirty(true);
                grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
            grid.EndEdit();

            EndBindings(grid);
            session.Record("grid_cell_set", grid.Name, new Dictionary<string, object?> {
                ["row"] = row,
                ["column"] = gridColumn.Name,
                ["previousValue"] = ToSerializable(previousValue),
                ["newValue"] = ToSerializable(cell.Value)
            });

            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["gridName"] = grid.Name,
                ["row"] = row,
                ["columnIndex"] = gridColumn.Index,
                ["columnName"] = gridColumn.Name,
                ["headerText"] = gridColumn.HeaderText,
                ["previousValue"] = ToSerializable(previousValue),
                ["previousFormattedValue"] = previousFormatted,
                ["newValue"] = ToSerializable(cell.Value),
                ["newFormattedValue"] = SafeString(() => cell.FormattedValue)
            };
        });
    }

    public Task<Dictionary<string, object?>> InvokeMethodAsync(
        string sessionId,
        string methodName,
        JsonElement? args) {
        return _staThread.InvokeAsync(async () => {
            var session = GetSession(sessionId);
            var method = ResolveMethod(session.Form.GetType(), methodName, args);
            var convertedArgs = BuildMethodArgs(session.Form, method, args);
            object? result;
            try {
                result = method.Invoke(session.Form, convertedArgs);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null) {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }

            result = await AwaitInvocationResultAsync(result);

            session.Record("method_invoked", session.Form.Name, new Dictionary<string, object?> {
                ["methodName"] = methodName
            });

            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["methodName"] = method.Name,
                ["result"] = ToSerializable(result)
            };
        });
    }

    private static async Task<object?> AwaitInvocationResultAsync(object? result) {
        if (result is not Task task)
            return result;

        await task;
        var resultProperty = task.GetType().GetProperty(
            "Result",
            BindingFlags.Instance | BindingFlags.Public);
        return resultProperty?.GetValue(task);
    }

    public Task<Dictionary<string, object?>> GetControlValueAsync(string sessionId, string controlName) {
        return _staThread.InvokeAsync(() => {
            var session = GetSession(sessionId);
            var control = ResolveControl(session.Form, controlName);
            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["controlName"] = control.Name,
                ["controlType"] = control.GetType().FullName,
                ["value"] = ReadControlValue(control)
            };
        });
    }

    public Task<Dictionary<string, object?>> SetControlValueAsync(
        string sessionId,
        string controlName,
        JsonElement value) {
        return _staThread.InvokeAsync(() => {
            var session = GetSession(sessionId);
            var control = ResolveControl(session.Form, controlName);
            var previousValue = ReadControlValue(control);
            WriteControlValue(control, value);

            session.Record("control_value_set", control.Name, new Dictionary<string, object?> {
                ["previousValue"] = previousValue,
                ["newValue"] = ReadControlValue(control)
            });

            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["controlName"] = control.Name,
                ["previousValue"] = previousValue,
                ["newValue"] = ReadControlValue(control)
            };
        });
    }

    public Task<Dictionary<string, object?>> GetEventsAsync(
        string sessionId,
        long afterSequence,
        int maxEvents) {
        return _staThread.InvokeAsync(() => {
            var session = GetSession(sessionId);
            var events = session.GetEvents(afterSequence, maxEvents)
                .Select(e => e.ToDictionary())
                .ToList();

            return new Dictionary<string, object?> {
                ["success"] = true,
                ["sessionId"] = sessionId,
                ["events"] = events,
                ["lastSequence"] = session.LastSequence
            };
        });
    }

    public void Dispose() {
        foreach (var sessionId in _sessions.Keys.ToArray()) {
            try {
                CloseFormAsync(sessionId).GetAwaiter().GetResult();
            }
            catch (Exception ex) {
                _logger.LogDebug(ex, "Failed to close headless form session {SessionId}", sessionId);
            }
        }

        _staThread.Dispose();
    }

    private HeadlessFormSession GetSession(string sessionId) {
        if (_sessions.TryGetValue(sessionId, out var session))
            return session;

        throw new InvalidOperationException($"Headless form session '{sessionId}' not found.");
    }

    private static Type ResolveFormType(Assembly assembly, string? formTypeName) {
        var formTypes = GetLoadableTypes(assembly)
            .Where(t => !t.IsAbstract && typeof(Form).IsAssignableFrom(t))
            .ToArray();

        if (!string.IsNullOrWhiteSpace(formTypeName)) {
            var exact = formTypes.FirstOrDefault(t =>
                string.Equals(t.FullName, formTypeName, StringComparison.Ordinal) ||
                string.Equals(t.Name, formTypeName, StringComparison.Ordinal));
            if (exact != null)
                return exact;

            throw new InvalidOperationException($"Form type '{formTypeName}' not found in {assembly.FullName}.");
        }

        if (formTypes.Length == 1)
            return formTypes[0];

        throw new InvalidOperationException(
            "formTypeName is required because the target assembly contains multiple forms: " +
            string.Join(", ", formTypes.Select(t => t.FullName)));
    }

    private static void ConfigureDebugRuntime(
        Assembly assembly,
        HeadlessAssemblyLoadContext loadContext,
        string? devProfile,
        bool offlineMode) {
        Environment.SetEnvironmentVariable("FORMCORE_ENVIRONMENT", "Development");
        if (!string.IsNullOrWhiteSpace(devProfile))
            Environment.SetEnvironmentVariable("DEV_PROFILE", devProfile);

        var gerirBdType = GetLoadableTypes(assembly)
            .FirstOrDefault(t => string.Equals(t.FullName, "GestaoPlantacoes.GerirBD", StringComparison.Ordinal));
        if (gerirBdType != null) {
            SetStaticMember(gerirBdType, "DevMode", true);
            SetStaticMember(gerirBdType, "OfflineSystem", offlineMode);
            SetStaticMember(gerirBdType, "IsInternetAvailable", !offlineMode);
            SetStaticMember(gerirBdType, "DevProfile", devProfile ?? string.Empty);
        }

        EnsureProgramServiceProvider(assembly, loadContext);
    }

    private static void EnsureProgramServiceProvider(Assembly assembly, HeadlessAssemblyLoadContext loadContext) {
        var programType = GetLoadableTypes(assembly)
            .FirstOrDefault(t => string.Equals(t.FullName, "GestaoPlantacoes.Program", StringComparison.Ordinal));
        if (programType == null)
            return;

        var serviceProviderProperty = programType.GetProperty(
            "ServiceProvider",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (serviceProviderProperty?.GetValue(null) != null)
            return;

        var configureServices = programType.GetMethod(
            "ConfigureServices",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var parameterType = configureServices?.GetParameters().FirstOrDefault()?.ParameterType;
        if (configureServices == null || parameterType == null)
            return;

        var services = Activator.CreateInstance(parameterType)
            ?? throw new InvalidOperationException($"Could not create {parameterType.FullName}.");
        configureServices.Invoke(null, new[] { services });

        var dependencyInjectionAssembly = loadContext.LoadDependency(new AssemblyName("Microsoft.Extensions.DependencyInjection"));
        var extensionType = dependencyInjectionAssembly?.GetType("Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions")
            ?? throw new InvalidOperationException("Could not load ServiceCollectionContainerBuilderExtensions.");
        var buildServiceProvider = extensionType
            .GetMethods(BindingFlags.Static | BindingFlags.Public)
            .FirstOrDefault(m =>
                m.Name == "BuildServiceProvider" &&
                m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType.IsAssignableFrom(parameterType));
        if (buildServiceProvider == null)
            throw new InvalidOperationException("Could not find BuildServiceProvider(IServiceCollection).");

        var provider = buildServiceProvider.Invoke(null, new[] { services });
        var setter = serviceProviderProperty?.GetSetMethod(nonPublic: true);
        if (setter == null)
            throw new InvalidOperationException("Program.ServiceProvider does not expose a setter.");

        setter.Invoke(null, new[] { provider });
    }

    private static void SetStaticMember(Type type, string name, object? value) {
        var property = type.GetProperty(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (property?.CanWrite == true) {
            property.SetValue(null, value);
            return;
        }

        var field = type.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        field?.SetValue(null, value);
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly) {
        try {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex) {
            return ex.Types.Where(t => t != null)!;
        }
    }

    private static object CreateInstance(Type type, JsonElement? constructorArgs) {
        var args = constructorArgs.HasValue && constructorArgs.Value.ValueKind == JsonValueKind.Array
            ? constructorArgs.Value.EnumerateArray().ToArray()
            : Array.Empty<JsonElement>();

        Exception? lastException = null;
        foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                     .OrderByDescending(c => c.IsPublic)) {
            var parameters = ctor.GetParameters();
            if (parameters.Length != args.Length)
                continue;

            try {
                var converted = new object?[parameters.Length];
                for (var i = 0; i < parameters.Length; i++)
                    converted[i] = ConvertJsonValue(args[i], parameters[i].ParameterType);

                return ctor.Invoke(converted);
            }
            catch (TargetInvocationException ex) {
                lastException = ex.InnerException ?? ex;
            }
            catch (Exception ex) {
                lastException = ex;
            }
        }

        if (lastException != null) {
            throw new InvalidOperationException(
                $"Constructor on {type.FullName} with {args.Length} argument(s) failed: {lastException}",
                lastException);
        }

        throw new InvalidOperationException($"No constructor on {type.FullName} accepts {args.Length} argument(s).");
    }

    private static void InvokeProtectedFormLoad(Form form) {
        var onLoad = typeof(Form).GetMethod("OnLoad", BindingFlags.Instance | BindingFlags.NonPublic);
        try {
            onLoad?.Invoke(form, new object?[] { EventArgs.Empty });
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null) {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static int CountControls(Control root) {
        return root.Controls.Cast<Control>().Sum(child => 1 + CountControls(child));
    }

    private static List<Dictionary<string, object?>> BuildControlTree(Control root, int depth) {
        if (depth < 0)
            return new List<Dictionary<string, object?>>();

        var children = new List<Dictionary<string, object?>>();
        foreach (Control child in root.Controls) {
            children.Add(new Dictionary<string, object?> {
                ["name"] = child.Name,
                ["text"] = child.Text,
                ["type"] = child.GetType().FullName,
                ["enabled"] = child.Enabled,
                ["visible"] = child.Visible,
                ["bounds"] = new Dictionary<string, int> {
                    ["x"] = child.Bounds.X,
                    ["y"] = child.Bounds.Y,
                    ["width"] = child.Bounds.Width,
                    ["height"] = child.Bounds.Height
                },
                ["children"] = BuildControlTree(child, depth - 1)
            });
        }

        return children;
    }

    private static Control ResolveControl(Control root, string controlName) {
        var fromField = ResolveFieldValue<Control>(root, controlName);
        if (fromField != null)
            return fromField;

        var byName = EnumerateControls(root)
            .FirstOrDefault(c => string.Equals(c.Name, controlName, StringComparison.OrdinalIgnoreCase));
        if (byName != null)
            return byName;

        throw new InvalidOperationException($"Control '{controlName}' not found.");
    }

    private static DataGridView ResolveGrid(Control root, string? gridName) {
        if (!string.IsNullOrWhiteSpace(gridName)) {
            var gridFromField = ResolveFieldValue<DataGridView>(root, gridName!);
            if (gridFromField != null)
                return gridFromField;

            var gridByName = EnumerateControls(root)
                .OfType<DataGridView>()
                .FirstOrDefault(g => string.Equals(g.Name, gridName, StringComparison.OrdinalIgnoreCase));
            if (gridByName != null)
                return gridByName;

            throw new InvalidOperationException($"DataGridView '{gridName}' not found.");
        }

        var grids = EnumerateControls(root).OfType<DataGridView>().ToArray();
        if (grids.Length == 1)
            return grids[0];

        if (grids.Length == 0)
            throw new InvalidOperationException("No DataGridView found in the form.");

        throw new InvalidOperationException(
            "gridName is required because the form contains multiple DataGridViews: " +
            string.Join(", ", grids.Select(g => g.Name)));
    }

    private static T? ResolveFieldValue<T>(object instance, string fieldName) where T : class {
        var currentType = instance.GetType();
        while (currentType != null) {
            var field = currentType.GetField(fieldName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field?.GetValue(instance) is T value)
                return value;

            currentType = currentType.BaseType;
        }

        return null;
    }

    private static IEnumerable<Control> EnumerateControls(Control root) {
        foreach (Control child in root.Controls) {
            yield return child;
            foreach (var descendant in EnumerateControls(child))
                yield return descendant;
        }
    }

    private static List<DataGridViewColumn> ResolveColumns(DataGridView grid, JsonElement? columns) {
        if (!columns.HasValue || columns.Value.ValueKind != JsonValueKind.Array)
            return grid.Columns.Cast<DataGridViewColumn>().ToList();

        return columns.Value.EnumerateArray()
            .Select(c => ResolveColumn(grid, c))
            .DistinctBy(c => c.Index)
            .OrderBy(c => c.Index)
            .ToList();
    }

    private static DataGridViewColumn ResolveColumn(DataGridView grid, JsonElement column) {
        if (column.ValueKind == JsonValueKind.Number) {
            var index = column.GetInt32();
            if (index >= 0 && index < grid.Columns.Count)
                return grid.Columns[index];

            throw new ArgumentOutOfRangeException(nameof(column), $"Column index {index} is out of range.");
        }

        var key = column.ValueKind == JsonValueKind.String ? column.GetString() : null;
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Column must be an index, Name, HeaderText, or DataPropertyName.");

        foreach (DataGridViewColumn candidate in grid.Columns) {
            if (string.Equals(candidate.Name, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.HeaderText, key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.DataPropertyName, key, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        throw new InvalidOperationException($"Column '{key}' not found.");
    }

    private static object? ConvertCellValue(DataGridViewCell cell, DataGridViewColumn column, JsonElement value) {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (cell is DataGridViewComboBoxCell comboCell)
            return ResolveComboBoxValue(comboCell, value);

        var targetType = cell.ValueType ?? column.ValueType ?? typeof(string);
        return ConvertJsonValue(value, targetType);
    }

    private static object? ResolveComboBoxValue(DataGridViewComboBoxCell cell, JsonElement value) {
        var raw = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        var dataSource = cell.DataSource ?? (cell.OwningColumn as DataGridViewComboBoxColumn)?.DataSource;
        var valueMember = cell.ValueMember;
        var displayMember = cell.DisplayMember;

        if (dataSource is IEnumerable enumerable && dataSource is not string) {
            foreach (var item in enumerable) {
                var itemValue = GetMemberValue(item, valueMember);
                var itemDisplay = GetMemberValue(item, displayMember);

                if (StringMatches(raw, itemValue) || StringMatches(raw, itemDisplay) || StringMatches(raw, item))
                    return itemValue ?? item;
            }
        }

        foreach (var item in cell.Items) {
            if (StringMatches(raw, item))
                return item;
        }

        return ConvertJsonValue(value, cell.ValueType ?? typeof(string));
    }

    private static object? GetMemberValue(object? item, string memberName) {
        if (item == null || string.IsNullOrWhiteSpace(memberName))
            return item;

        if (item is DataRowView rowView && rowView.Row.Table.Columns.Contains(memberName))
            return rowView[memberName];

        var property = TypeDescriptor.GetProperties(item).Find(memberName, true);
        return property?.GetValue(item);
    }

    private static bool StringMatches(string? expected, object? actual) {
        return string.Equals(expected, Convert.ToString(actual, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    private static void EndBindings(DataGridView grid) {
        if (grid.DataSource is BindingSource bindingSource) {
            bindingSource.EndEdit();
            return;
        }

        if (grid.DataSource is IEditableObject editable)
            editable.EndEdit();
    }

    private static MethodInfo ResolveMethod(Type type, string methodName, JsonElement? args) {
        var argCount = args.HasValue && args.Value.ValueKind == JsonValueKind.Array
            ? args.Value.GetArrayLength()
            : 0;

        var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal))
            .ToArray();

        var exact = methods.FirstOrDefault(m => m.GetParameters().Length == argCount);
        if (exact != null)
            return exact;

        var eventHandler = methods.FirstOrDefault(m => {
            var parameters = m.GetParameters();
            return argCount == 0 &&
                   parameters.Length == 2 &&
                   typeof(EventArgs).IsAssignableFrom(parameters[1].ParameterType);
        });
        if (eventHandler != null)
            return eventHandler;

        throw new InvalidOperationException($"Method '{methodName}' not found with {argCount} argument(s).");
    }

    private static object?[] BuildMethodArgs(Form form, MethodInfo method, JsonElement? args) {
        var parameters = method.GetParameters();
        if (!args.HasValue || args.Value.ValueKind != JsonValueKind.Array) {
            if (parameters.Length == 2 && typeof(EventArgs).IsAssignableFrom(parameters[1].ParameterType))
                return new object?[] { form, EventArgs.Empty };

            return Array.Empty<object?>();
        }

        var jsonArgs = args.Value.EnumerateArray().ToArray();
        if (jsonArgs.Length == 0
            && parameters.Length == 2
            && typeof(EventArgs).IsAssignableFrom(parameters[1].ParameterType))
            return new object?[] { form, EventArgs.Empty };

        if (jsonArgs.Length != parameters.Length)
            throw new ArgumentException($"Method '{method.Name}' expects {parameters.Length} argument(s), got {jsonArgs.Length}.");

        var converted = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            converted[i] = ConvertJsonValue(jsonArgs[i], parameters[i].ParameterType);

        return converted;
    }

    private static object? ConvertJsonValue(JsonElement value, Type targetType) {
        var nullableType = Nullable.GetUnderlyingType(targetType);
        if (nullableType != null)
            targetType = nullableType;

        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return targetType.IsValueType && nullableType == null ? Activator.CreateInstance(targetType) : null;

        if (targetType == typeof(string))
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        if (targetType == typeof(bool))
            return value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.String && bool.Parse(value.GetString()!));
        if (targetType == typeof(int))
            return value.ValueKind == JsonValueKind.Number ? value.GetInt32() : int.Parse(value.GetString()!, CultureInfo.InvariantCulture);
        if (targetType == typeof(long))
            return value.ValueKind == JsonValueKind.Number ? value.GetInt64() : long.Parse(value.GetString()!, CultureInfo.InvariantCulture);
        if (targetType == typeof(decimal))
            return value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture);
        if (targetType == typeof(double))
            return value.ValueKind == JsonValueKind.Number ? value.GetDouble() : double.Parse(value.GetString()!, CultureInfo.InvariantCulture);
        if (targetType == typeof(DateTime))
            return value.ValueKind == JsonValueKind.String ? DateTime.Parse(value.GetString()!, CultureInfo.CurrentCulture) : value.GetDateTime();
        if (targetType.IsEnum)
            return value.ValueKind == JsonValueKind.Number
                ? Enum.ToObject(targetType, value.GetInt32())
                : Enum.Parse(targetType, value.GetString()!, true);
        if (targetType == typeof(object))
            return ToSerializable(value);

        return Convert.ChangeType(value.ToString(), targetType, CultureInfo.InvariantCulture);
    }

    private static object? ReadControlValue(Control control) {
        return control switch {
            TextBoxBase textBox => textBox.Text,
            ComboBox comboBox => new Dictionary<string, object?> {
                ["text"] = comboBox.Text,
                ["selectedIndex"] = comboBox.SelectedIndex,
                ["selectedValue"] = ToSerializable(comboBox.SelectedValue),
                ["selectedItem"] = ToSerializable(comboBox.SelectedItem)
            },
            ListBox listBox => new Dictionary<string, object?> {
                ["text"] = listBox.Text,
                ["selectedIndex"] = listBox.SelectedIndex,
                ["selectedValue"] = ToSerializable(listBox.SelectedValue),
                ["selectedItem"] = ToSerializable(listBox.SelectedItem),
                ["selectedItems"] = listBox.SelectedItems.Cast<object>().Select(ToSerializable).ToList(),
                ["items"] = listBox.Items.Cast<object>().Select(ToSerializable).ToList()
            },
            DateTimePicker dateTimePicker => dateTimePicker.Value,
            CheckBox checkBox => checkBox.Checked,
            RadioButton radioButton => radioButton.Checked,
            NumericUpDown numericUpDown => numericUpDown.Value,
            Label label => label.Text,
            DataGridView grid => new Dictionary<string, object?> {
                ["rowCount"] = grid.Rows.Cast<DataGridViewRow>().Count(r => !r.IsNewRow),
                ["columnCount"] = grid.Columns.Count
            },
            _ => control.Text
        };
    }

    private static void WriteControlValue(Control control, JsonElement value) {
        switch (control) {
            case TextBoxBase textBox:
                textBox.Text = Convert.ToString(ConvertJsonValue(value, typeof(string)), CultureInfo.InvariantCulture);
                break;
            case ComboBox comboBox:
                SetComboBoxValue(comboBox, value);
                break;
            case ListBox listBox:
                SetListBoxValue(listBox, value);
                break;
            case DateTimePicker dateTimePicker:
                dateTimePicker.Value = (DateTime)ConvertJsonValue(value, typeof(DateTime))!;
                break;
            case CheckBox checkBox:
                checkBox.Checked = (bool)ConvertJsonValue(value, typeof(bool))!;
                break;
            case RadioButton radioButton:
                radioButton.Checked = (bool)ConvertJsonValue(value, typeof(bool))!;
                break;
            case NumericUpDown numericUpDown:
                numericUpDown.Value = (decimal)ConvertJsonValue(value, typeof(decimal))!;
                break;
            default:
                control.Text = Convert.ToString(ConvertJsonValue(value, typeof(string)), CultureInfo.InvariantCulture);
                break;
        }
    }

    private static void SetComboBoxValue(ComboBox comboBox, JsonElement value) {
        var raw = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();

        if (TryParseExplicitIndex(raw, comboBox.Items.Count, out var explicitIndex)) {
            comboBox.SelectedIndex = explicitIndex;
            return;
        }

        for (var i = 0; i < comboBox.Items.Count; i++) {
            var item = comboBox.Items[i];
            var itemValue = GetMemberValue(item, comboBox.ValueMember);
            var itemDisplay = GetMemberValue(item, comboBox.DisplayMember);
            if (StringMatches(raw, itemValue) || StringMatches(raw, itemDisplay) || StringMatches(raw, item)) {
                comboBox.SelectedIndex = i;
                return;
            }
        }

        comboBox.Text = raw ?? string.Empty;
    }

    private static void SetListBoxValue(ListBox listBox, JsonElement value) {
        listBox.ClearSelected();

        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return;

        var values = value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()).ToArray()
            : new[] { value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString() };

        foreach (var raw in values.Where(v => !string.IsNullOrWhiteSpace(v))) {
            if (TryParseExplicitIndex(raw, listBox.Items.Count, out var explicitIndex)) {
                listBox.SetSelected(explicitIndex, true);
                if (listBox.SelectionMode == SelectionMode.One)
                    break;
                continue;
            }

            for (var i = 0; i < listBox.Items.Count; i++) {
                var item = listBox.Items[i];
                var itemValue = GetMemberValue(item, listBox.ValueMember);
                var itemDisplay = GetMemberValue(item, listBox.DisplayMember);
                if (!StringMatches(raw, itemValue) && !StringMatches(raw, itemDisplay) && !StringMatches(raw, item))
                    continue;

                listBox.SetSelected(i, true);
                break;
            }

            if (listBox.SelectionMode == SelectionMode.One && listBox.SelectedIndex >= 0)
                break;
        }
    }

    private static bool TryParseExplicitIndex(string? raw, int itemCount, out int index) {
        index = -1;
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("index:", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!int.TryParse(raw["index:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            throw new ArgumentException($"Invalid explicit selection index '{raw}'.");

        if (parsed < 0 || parsed >= itemCount)
            throw new ArgumentOutOfRangeException(nameof(raw), $"Selection index {parsed} is out of range 0..{Math.Max(itemCount - 1, 0)}.");

        index = parsed;
        return true;
    }

    private static string? SafeString(Func<object?> getValue) {
        try {
            return Convert.ToString(getValue(), CultureInfo.CurrentCulture);
        }
        catch {
            return null;
        }
    }

    private static object? ToSerializable(object? value) {
        if (value == null || value == DBNull.Value)
            return null;

        if (value is JsonElement element)
            return element.ValueKind switch {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.TryGetInt64(out var longValue) ? longValue : element.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                JsonValueKind.Array => element.EnumerateArray().Select(e => ToSerializable(e)).ToList(),
                JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => ToSerializable(p.Value)),
                _ => element.ToString()
            };

        var type = value.GetType();
        if (type.IsPrimitive || value is string or decimal or DateTime or Guid or TimeSpan)
            return value;

        if (value is DataRowView rowView)
            return rowView.Row.Table.Columns.Cast<DataColumn>()
                .ToDictionary(c => c.ColumnName, c => ToSerializable(rowView[c.ColumnName]));

        return Convert.ToString(value, CultureInfo.CurrentCulture);
    }

    private static void SubscribeControlTree(HeadlessFormSession session, Control root) {
        root.ControlAdded += (_, e) => {
            if (e.Control == null)
                return;

            SubscribeControlTree(session, e.Control);
            session.Record("control_added", e.Control.Name, new Dictionary<string, object?> {
                ["type"] = e.Control.GetType().FullName
            });
        };

        root.TextChanged += (_, _) => session.Record("text_changed", root.Name, new Dictionary<string, object?> {
            ["text"] = root.Text
        });

        if (root is DataGridView grid)
            SubscribeGrid(session, grid);

        foreach (Control child in root.Controls)
            SubscribeControlTree(session, child);
    }

    private static void SubscribeGrid(HeadlessFormSession session, DataGridView grid) {
        grid.CellValueChanged += (_, e) => session.Record("grid_cell_value_changed", grid.Name, new Dictionary<string, object?> {
            ["row"] = e.RowIndex,
            ["column"] = e.ColumnIndex
        });
        grid.DataBindingComplete += (_, e) => session.Record("grid_data_binding_complete", grid.Name, new Dictionary<string, object?> {
            ["listChangedType"] = e.ListChangedType.ToString()
        });
        grid.DataError += (_, e) => session.Record("grid_data_error", grid.Name, new Dictionary<string, object?> {
            ["row"] = e.RowIndex,
            ["column"] = e.ColumnIndex,
            ["context"] = e.Context.ToString(),
            ["exception"] = e.Exception?.Message
        });
        grid.RowsAdded += (_, e) => session.Record("grid_rows_added", grid.Name, new Dictionary<string, object?> {
            ["rowIndex"] = e.RowIndex,
            ["rowCount"] = e.RowCount
        });
        grid.RowsRemoved += (_, e) => session.Record("grid_rows_removed", grid.Name, new Dictionary<string, object?> {
            ["rowIndex"] = e.RowIndex,
            ["rowCount"] = e.RowCount
        });
    }

    private sealed class HeadlessAssemblyLoadContext : AssemblyLoadContext {
        private readonly string _mainAssemblyDirectory;
        private readonly AssemblyDependencyResolver _resolver;

        public HeadlessAssemblyLoadContext(string mainAssemblyPath) : base(isCollectible: true) {
            _mainAssemblyDirectory = Path.GetDirectoryName(mainAssemblyPath) ?? Environment.CurrentDirectory;
            _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName) {
            if (ShouldUseSharedFrameworkAssembly(assemblyName))
                return null;

            var assemblyPath = _resolver.ResolveAssemblyToPath(assemblyName);
            assemblyPath ??= ResolveFromNearbyDirectories(assemblyName);
            assemblyPath ??= ResolveFromSharedFrameworks(assemblyName);
            assemblyPath ??= ResolveFromNuGetCache(assemblyName);
            return assemblyPath != null ? LoadFromAssemblyPath(assemblyPath) : null;
        }

        public Assembly? LoadDependency(AssemblyName assemblyName) {
            return Load(assemblyName);
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName) {
            var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return libraryPath != null ? LoadUnmanagedDllFromPath(libraryPath) : 0;
        }

        private string? ResolveFromNearbyDirectories(AssemblyName assemblyName) {
            var fileName = $"{assemblyName.Name}.dll";
            var directory = new DirectoryInfo(_mainAssemblyDirectory);

            for (var i = 0; i < 3 && directory != null; i++, directory = directory.Parent) {
                var candidate = Path.Combine(directory.FullName, fileName);
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        private static string? ResolveFromNuGetCache(AssemblyName assemblyName) {
            if (string.IsNullOrWhiteSpace(assemblyName.Name))
                return null;

            var packageRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget",
                "packages",
                assemblyName.Name.ToLowerInvariant());

            if (!Directory.Exists(packageRoot))
                return null;

            var versions = Directory.EnumerateDirectories(packageRoot)
                .Select(path => new { Path = path, Version = TryParsePackageVersion(Path.GetFileName(path)) })
                .Where(item => item.Version != null)
                .OrderByDescending(item => item.Version)
                .Select(item => item.Path)
                .ToList();

            var preferredTfms = new[] { "net9.0", "net8.0", "net7.0", "net6.0", "netstandard2.1", "netstandard2.0" };
            foreach (var versionPath in versions) {
                foreach (var tfm in preferredTfms) {
                    var candidate = Path.Combine(versionPath, "lib", tfm, $"{assemblyName.Name}.dll");
                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            return null;
        }

        private static string? ResolveFromSharedFrameworks(AssemblyName assemblyName) {
            if (string.IsNullOrWhiteSpace(assemblyName.Name))
                return null;

            var runtimeDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
            var sharedRoot = runtimeDirectory == null
                ? null
                : Directory.GetParent(runtimeDirectory)?.Parent?.FullName;
            if (sharedRoot == null || !Directory.Exists(sharedRoot))
                return null;

            var frameworks = new[] {
                "Microsoft.WindowsDesktop.App",
                "Microsoft.AspNetCore.App",
                "Microsoft.NETCore.App"
            };
            var runtimeVersion = Environment.Version;

            foreach (var framework in frameworks) {
                var frameworkRoot = Path.Combine(sharedRoot, framework);
                if (!Directory.Exists(frameworkRoot))
                    continue;

                var versions = Directory.EnumerateDirectories(frameworkRoot)
                    .Select(path => new { Path = path, Version = TryParsePackageVersion(Path.GetFileName(path)) })
                    .Where(item => item.Version != null)
                    .Where(item =>
                        item.Version!.Major == runtimeVersion.Major &&
                        item.Version.Minor == runtimeVersion.Minor)
                    .OrderByDescending(item => item.Version)
                    .ToList();

                var candidate = versions
                    .Select(item => Path.Combine(item.Path, $"{assemblyName.Name}.dll"))
                    .FirstOrDefault(File.Exists);
                if (candidate != null)
                    return candidate;
            }

            return null;
        }

        private static bool ShouldUseSharedFrameworkAssembly(AssemblyName assemblyName) {
            return assemblyName.Name is
                "System.ComponentModel" or
                "System.ComponentModel.Annotations" or
                "System.ComponentModel.Primitives" or
                "System.ComponentModel.TypeConverter" or
                "System.Drawing" or
                "System.Drawing.Common" or
                "System.Drawing.Primitives" or
                "System.Runtime.CompilerServices.Unsafe" or
                "System.Windows.Forms" or
                "System.Windows.Forms.Primitives" or
                "Microsoft.Win32.SystemEvents";
        }

        private static Version? TryParsePackageVersion(string? version) {
            if (string.IsNullOrWhiteSpace(version))
                return null;

            var dashIndex = version.IndexOf('-');
            if (dashIndex >= 0)
                version = version[..dashIndex];

            return Version.TryParse(version, out var parsed) ? parsed : null;
        }
    }

    private sealed class HeadlessStaThread : IDisposable {
        private readonly TaskCompletionSource<Form> _ownerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _thread;

        public HeadlessStaThread() {
            _thread = new Thread(ThreadMain) {
                IsBackground = true,
                Name = "winforms-mcp-headless-sta"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        public Form OwnerForm => _ownerReady.Task.GetAwaiter().GetResult();

        public Task<T> InvokeAsync<T>(Func<T> action) {
            var owner = OwnerForm;
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.BeginInvoke(new System.Windows.Forms.MethodInvoker(() => {
                try {
                    tcs.SetResult(action());
                }
                catch (Exception ex) {
                    tcs.SetException(ex);
                }
            }));
            return tcs.Task;
        }

        public Task<T> InvokeAsync<T>(Func<Task<T>> action) {
            var owner = OwnerForm;
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.BeginInvoke(new System.Windows.Forms.MethodInvoker(async () => {
                try {
                    tcs.SetResult(await action());
                }
                catch (Exception ex) {
                    tcs.SetException(ex);
                }
            }));
            return tcs.Task;
        }

        public void Dispose() {
            if (!_ownerReady.Task.IsCompletedSuccessfully)
                return;

            var owner = OwnerForm;
            owner.BeginInvoke(new System.Windows.Forms.MethodInvoker(() => {
                owner.Close();
                owner.Dispose();
                Application.ExitThread();
            }));
        }

        private void ThreadMain() {
            try {
                Application.EnableVisualStyles();
            }
            catch {
                // Visual styles are process-wide; ignore if another component already initialized them.
            }

            var owner = new Form {
                Name = "WinFormsMcpHeadlessOwner",
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000),
                Size = new Size(1, 1),
                Opacity = 0
            };
            owner.CreateControl();
            _ = owner.Handle;
            _ownerReady.SetResult(owner);
            Application.Run(owner);
        }
    }

    private sealed class HeadlessFormSession {
        private readonly object _eventsLock = new();
        private long _nextSequence;
        private ModalDialogWatcher? _modalDialogWatcher;

        public HeadlessFormSession(
            string sessionId,
            string assemblyPath,
            string? workingDirectory,
            string formTypeName,
            Form form,
            AssemblyLoadContext loadContext) {
            SessionId = sessionId;
            AssemblyPath = assemblyPath;
            WorkingDirectory = workingDirectory;
            FormTypeName = formTypeName;
            Form = form;
            LoadContext = loadContext;
        }

        public string SessionId { get; }
        public string AssemblyPath { get; }
        public string? WorkingDirectory { get; }
        public string FormTypeName { get; }
        public Form Form { get; }
        public AssemblyLoadContext LoadContext { get; }
        public List<HeadlessEvent> Events { get; } = new();
        public long LastSequence => _nextSequence;

        public void StartModalDialogWatcher() {
            _modalDialogWatcher ??= new ModalDialogWatcher(this);
            _modalDialogWatcher.Start();
        }

        public void StopModalDialogWatcher() {
            _modalDialogWatcher?.Dispose();
            _modalDialogWatcher = null;
        }

        public void Record(string type, string? source, Dictionary<string, object?>? data = null) {
            lock (_eventsLock) {
                Events.Add(new HeadlessEvent(
                    Interlocked.Increment(ref _nextSequence),
                    DateTimeOffset.Now,
                    type,
                    source,
                    data ?? new Dictionary<string, object?>()));

                if (Events.Count > 1000)
                    Events.RemoveRange(0, Events.Count - 1000);
            }
        }

        public List<HeadlessEvent> GetEvents(long afterSequence, int maxEvents) {
            lock (_eventsLock) {
                return Events
                    .Where(e => e.Sequence > afterSequence)
                    .Take(Math.Max(maxEvents, 1))
                    .ToList();
            }
        }
    }

    private sealed class ModalDialogWatcher : IDisposable {
        private const uint WmCommand = 0x0111;
        private const uint WmClose = 0x0010;
        private const uint BmClick = 0x00F5;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const int IdOk = 1;

        private readonly HeadlessFormSession _session;
        private readonly CancellationTokenSource _cts = new();
        private readonly HashSet<IntPtr> _handledWindows = new();
        private readonly int _processId = Environment.ProcessId;
        private Thread? _thread;

        public ModalDialogWatcher(HeadlessFormSession session) {
            _session = session;
        }

        public void Start() {
            if (_thread != null)
                return;

            _thread = new Thread(WatchLoop) {
                IsBackground = true,
                Name = "winforms-mcp-headless-modal-dialog-watcher"
            };
            _thread.Start();
        }

        public void Dispose() {
            _cts.Cancel();
            _thread?.Join(millisecondsTimeout: 500);
            _cts.Dispose();
        }

        private void WatchLoop() {
            while (!_cts.IsCancellationRequested) {
                try {
                    ScanWindows();
                }
                catch {
                    // Dialog capture must never break the headless session.
                }

                Thread.Sleep(100);
            }
        }

        private void ScanWindows() {
            EnumWindows((hWnd, _) => {
                if (_handledWindows.Contains(hWnd))
                    return true;

                if (!IsWindowVisible(hWnd))
                    return true;

                GetWindowThreadProcessId(hWnd, out var processId);
                if (processId != _processId)
                    return true;

                var className = GetWindowClassName(hWnd);
                if (!string.Equals(className, "#32770", StringComparison.Ordinal))
                    return true;

                _handledWindows.Add(hWnd);
                CaptureAndDismissDialog(hWnd, className);
                return true;
            }, IntPtr.Zero);
        }

        private void CaptureAndDismissDialog(IntPtr hWnd, string className) {
            MoveDialogOffscreen(hWnd);

            var title = GetWindowTextValue(hWnd);
            var children = GetChildWindowTexts(hWnd);
            var buttons = children
                .Where(c => string.Equals(c.ClassName, "Button", StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var messageLines = children
                .Where(c => !string.Equals(c.ClassName, "Button", StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Where(t => !string.Equals(t, title, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            _session.Record("modal_dialog", title, new Dictionary<string, object?> {
                ["title"] = title,
                ["text"] = string.Join(Environment.NewLine, messageLines),
                ["buttons"] = buttons,
                ["className"] = className,
                ["hiddenOffscreen"] = true,
                ["autoDismissed"] = true,
                ["hwnd"] = hWnd.ToInt64()
            });

            var preferredButton = children
                .FirstOrDefault(c =>
                    string.Equals(c.ClassName, "Button", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(c.Text, "OK", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(c.Text, "&OK", StringComparison.OrdinalIgnoreCase)));
            if (preferredButton.Handle == IntPtr.Zero) {
                preferredButton = children
                    .FirstOrDefault(c => string.Equals(c.ClassName, "Button", StringComparison.OrdinalIgnoreCase));
            }

            if (preferredButton.Handle != IntPtr.Zero)
                SendMessage(preferredButton.Handle, BmClick, IntPtr.Zero, IntPtr.Zero);

            SendMessage(hWnd, WmCommand, new IntPtr(IdOk), IntPtr.Zero);

            if (IsWindow(hWnd))
                PostMessage(hWnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        }

        private static void MoveDialogOffscreen(IntPtr hWnd) {
            SetWindowPos(
                hWnd,
                IntPtr.Zero,
                -32000,
                -32000,
                0,
                0,
                SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }

        private static List<(IntPtr Handle, string ClassName, string Text)> GetChildWindowTexts(IntPtr hWnd) {
            var children = new List<(IntPtr Handle, string ClassName, string Text)>();
            EnumChildWindows(hWnd, (child, _) => {
                children.Add((child, GetWindowClassName(child), GetWindowTextValue(child)));
                return true;
            }, IntPtr.Zero);
            return children;
        }

        private static string GetWindowTextValue(IntPtr hWnd) {
            var buffer = new StringBuilder(1024);
            _ = GetWindowText(hWnd, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        private static string GetWindowClassName(IntPtr hWnd) {
            var buffer = new StringBuilder(256);
            _ = GetClassName(hWnd, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint flags);
    }

    private sealed record HeadlessEvent(
        long Sequence,
        DateTimeOffset Timestamp,
        string Type,
        string? Source,
        Dictionary<string, object?> Data) {
        public Dictionary<string, object?> ToDictionary() {
            return new Dictionary<string, object?> {
                ["sequence"] = Sequence,
                ["timestamp"] = Timestamp,
                ["type"] = Type,
                ["source"] = Source,
                ["data"] = Data
            };
        }
    }
}
