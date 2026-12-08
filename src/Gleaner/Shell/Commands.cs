using System.Text;

namespace Gleaner.Shell;

/// <summary>The pane a shortcut applies to (the focused pane decides).</summary>
internal enum CommandContext
{
    Global,
    Tree,
    List,
    Viewer,
    Queue,
    Log,
}

/// <summary>
/// One command of the main window: the single source for key bindings, menu items (text + shortcut display) and the
/// keyboard sheet (F1). A command without <see cref="Execute"/> only documents keys handled by another view.
/// </summary>
internal sealed class AppCommand
{
    public AppCommand(string id, CommandContext context, string text, string description, Keys[] keys,
        Func<Task>? execute, Func<bool>? canExecute = null, Func<bool>? isChecked = null)
    {
        Id = id;
        Context = context;
        Text = text;
        Description = description;
        Keys = keys;
        Execute = execute;
        CanExecute = canExecute;
        IsChecked = isChecked;
    }

    public string Id { get; }
    public CommandContext Context { get; }

    /// <summary>Menu text (may contain an '&amp;' mnemonic).</summary>
    public string Text { get; }

    /// <summary>What the command does (keyboard sheet).</summary>
    public string Description { get; }

    public Keys[] Keys { get; }
    public Func<Task>? Execute { get; }
    public Func<bool>? CanExecute { get; }
    public Func<bool>? IsChecked { get; }

    /// <summary>False for keys documented here but handled by another view (the download queue, the log).</summary>
    public bool IsBound => Execute is not null;

    /// <summary>The command's name in message titles and the log: the menu text without its mnemonic and ellipsis.</summary>
    public string Name => Text.Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&").TrimEnd('.');

    public bool IsEnabled() => Execute is not null && (CanExecute?.Invoke() ?? true);
}

/// <summary>All commands, indexed by id and by (context, keys).</summary>
internal sealed class CommandTable
{
    private readonly List<AppCommand> _all = new();
    private readonly Dictionary<string, AppCommand> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<(CommandContext, Keys), AppCommand> _byKey = new();

    public IReadOnlyList<AppCommand> All => _all;

    public AppCommand this[string id] =>
        _byId.TryGetValue(id, out var command) ? command : throw new KeyNotFoundException($"Unknown command \"{id}\".");

    public AppCommand Add(string id, CommandContext context, string text, string description, Keys[] keys,
        Func<Task>? execute, Func<bool>? canExecute = null, Func<bool>? isChecked = null)
    {
        var command = new AppCommand(id, context, text, description, keys, execute, canExecute, isChecked);
        if (!_byId.TryAdd(id, command)) throw new InvalidOperationException($"Duplicate command id \"{id}\".");
        foreach (var key in keys)
        {
            if (!_byKey.TryAdd((context, key), command))
                throw new InvalidOperationException($"{KeyNames.Format(key)} is bound twice in the {context} context.");
        }
        _all.Add(command);
        return command;
    }

    /// <summary>The bound command for this key in this context, or null.</summary>
    public AppCommand? Find(CommandContext context, Keys keyData) =>
        _byKey.TryGetValue((context, keyData), out var command) && command.IsBound ? command : null;
}

/// <summary>Human readable key names ("Ctrl+Shift+A", "Shift+F5", "Space").</summary>
internal static class KeyNames
{
    public static string Format(Keys keyData)
    {
        var sb = new StringBuilder();
        if ((keyData & Keys.Control) != 0) sb.Append("Ctrl+");
        if ((keyData & Keys.Alt) != 0) sb.Append("Alt+");
        if ((keyData & Keys.Shift) != 0) sb.Append("Shift+");
        Keys code = keyData & Keys.KeyCode;
        sb.Append(code switch
        {
            Keys.Space => "Space",
            Keys.Enter => "Enter",
            Keys.Escape => "Esc",
            Keys.Delete => "Delete",
            Keys.Back => "Backspace",
            Keys.Up => "Up",
            Keys.Down => "Down",
            Keys.Left => "Left",
            Keys.Right => "Right",
            Keys.Home => "Home",
            Keys.End => "End",
            Keys.PageUp => "PageUp",
            Keys.PageDown => "PageDown",
            >= Keys.D0 and <= Keys.D9 => ((char)('0' + (code - Keys.D0))).ToString(),
            >= Keys.NumPad0 and <= Keys.NumPad9 => "Num " + (char)('0' + (code - Keys.NumPad0)),
            >= Keys.A and <= Keys.Z => ((char)code).ToString(),
            _ => code.ToString(),
        });
        return sb.ToString();
    }

    /// <summary>The keys of a command for the keyboard sheet ("Enter, Ctrl+Enter"); keypad aliases are left out.</summary>
    public static string Format(IEnumerable<Keys> keys) =>
        string.Join(", ", keys.Where(k => (k & Keys.KeyCode) is < Keys.NumPad0 or > Keys.NumPad9).Select(Format));

    public static string ContextName(CommandContext context) => context switch
    {
        CommandContext.Global => "Global",
        CommandContext.Tree => "Group tree",
        CommandContext.List => "Article list",
        CommandContext.Viewer => "Article body",
        CommandContext.Queue => "Downloads",
        CommandContext.Log => "Log",
        _ => context.ToString(),
    };
}
