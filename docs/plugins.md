# Plugins

A plugin is a .NET class library that adds to avamux without necessarily adding a page: right-click menu items (with
submenus) in the wiki editor, the wiki preview, the wiki's folder tree and terminals; watch kinds; AI chat providers;
AI workload sources and leases; a settings panel or a Settings section of its own; pages in the navigation and
commands of its own; and a say before avamux quits.
[AI Actions](ai-actions.md), [Startup](startup.md), [Dock](dock.md) and [Ports](ports.md) are plugins, and ship with avamux,
switched off until you switch them on under Settings → Plugins (or `avamux plugin enable <id>`).

There are three interfaces, all in `src/Avamux.Plugin.Abstractions`:

| Interface | What it adds | More |
|---|---|---|
| `IAvamuxPlugin` | Anything below, registered when it is switched on. | This page. |
| `IPagePlugin` | A page in the navigation. | [Custom pages](custom-pages.md#plugin) |
| `IWatchProvider` | A kind of watch, on its own or from an `IAvamuxPlugin`. | [Watching](watches.md#plugin-watches) |

Plugins are fully trusted: they run inside avamux with everything it can do. Only load DLLs you trust.

## Writing one

Implement `Avamux.Plugins.IAvamuxPlugin`. The class needs a public parameterless constructor.

```csharp
public sealed class WordCount : IAvamuxPlugin, IMenuContributor
{
    private IPluginContext? _context;

    public string Id => "word-count";                       // stable, lower case with dashes
    public string Name => "Word count";
    public string Description => "Counts the words in the selection.";

    public void Activate(IPluginContext context)
    {
        _context = context;
        context.AddMenuItems(this);
    }

    public void Deactivate() => _context = null;            // registrations are taken back by avamux

    public IEnumerable<PluginMenuItem> Items(MenuContext menu)
    {
        if (_context is { } ctx && menu.SelectedText.Length > 0)
            yield return PluginMenuItem.Command("Count Words", () =>
                ctx.Toast("Words selected", menu.SelectedText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length.ToString()));
    }
}
```

`samples/menu-plugin/` is a complete pageless plugin: a submenu in the wiki editor (change case, insert the date,
count words), an item in terminals' menus, and a watch kind. Its project file shows how to reference Avalonia and the
abstractions without shipping them (see [Custom pages](custom-pages.md#the-project)).

### Activate and Deactivate

`Activate(IPluginContext context)` is called when avamux starts or the plugin is switched on. Register what the plugin
adds there:

| Registration | Adds |
|---|---|
| `AddMenuItems(IMenuContributor)` | Right-click menu items. |
| `AddWatchProvider(IWatchProvider)` | A watch kind. |
| `AddAiProvider(IAiProvider)` | A kind of AI Chat provider. |
| `AddWorkloadSource(IWorkloadSource)` | Workloads from somewhere else (another machine's queue, its models and jobs). See [AI Workloads](ai-workloads.md#for-plugins). |
| `AddLeaseProvider(IWorkloadLeaseProvider)` | Leases a profile must get before it starts. |
| `AddSettingsView(Func<object>)` | A panel under Settings → Plugins. |
| `AddToolPack(AiToolPack)` | Tools for models, offered while [MCP tools](mcp.md) is installed and on. See [MCP tools](mcp.md#for-plugins). |
| `SetToolHost(IAiToolHost)` | Becomes what hands tools to models. MCP tools does this; one plugin at a time. |
| `AddPage(PluginPage)` | A page in the navigation, after avamux's own. [More below](#pages-and-commands). |
| `AddCommand(PluginCommand)` | A command for the command line, the dashboard and other plugins: `avamux <group> …`. |
| `AddFileHandler(PluginFileHandler)` | A way to open a kind of file handed to avamux, offered in [Settings → Open with avamux](open-with.md) beside avamux's own (the Data plugin adds one for `.sql`). |
| `AddAction(PluginAction)` | An action for the command palette and which-key, with the keys it would like. [More below](#actions). |

`Deactivate()` is called when the plugin is switched off, reloaded, or avamux quits. avamux takes every registration
back itself, so `Deactivate` only has to stop what the plugin started on its own: timers, processes.

### Menus

An `IMenuContributor` is asked for its items every time a menu opens, so items can follow the selection. It gets a
`MenuContext`:

| Member | What it is |
|---|---|
| `Menu` | Which menu: `Menus.WikiEditor`, `Menus.WikiPreview`, `Menus.WikiTree` (a page, file or folder in the tree or the Tags view) or `Menus.Terminal`. |
| `WikiPath`, `IsFolder` | The wiki page, file or folder the menu is about (wiki-relative, `/` separated), if any, and whether it is a folder. |
| `SelectedText` | The selected text in the editor, preview or terminal; empty when nothing is selected. |
| `TerminalId` | In terminal menus, the terminal (pane) the menu was opened in. |
| `Editor` | In wiki editor and preview menus, the open page as an `IWikiEditor`. |

`IWikiEditor` (call it from the UI thread) reads the page as it is, unsaved edits included (`Path`, `Text`,
`SelectedText`), and changes it, each change one undo step:

- `ReplaceSelection(text)`: replaces the selection, or inserts at the caret when nothing is selected;
- `ReplaceText(text)`: replaces the whole page, keeping the scroll position;
- `InsertAfterSelection(text)`: inserts on a new line after the selection or the caret's line;
- `Save()`: saves the page now.

`IsReadOnly` is true for files that cannot be edited (pictures, big files) and while the page is read only.

A `PluginMenuItem` is a command (`PluginMenuItem.Command(header, onClick, icon)`), a submenu
(`PluginMenuItem.Submenu(header, children, icon)`) or a separator. Icons are named as in Settings → Custom pages
(`robot`, `tag`, `sparkles`…). `OnClick` runs on the UI thread; an exception it throws is shown to the user and
logged.

### Pages and commands

A plugin's page is listed in the navigation while the plugin is on; `avamux app nav <id>` and the command palette reach
it too. Its control is made the first time the page is shown, and disposed (when it is `IDisposable`) once the plugin
is switched off. A control that implements `IPageVisibility` hears when it comes into view and leaves it.

Three more interfaces on a page's control are optional:

| Interface | What it does |
|---|---|
| `IPageFocus` | `FocusDefault()` gives the keyboard to what the page is for when it is gone to from the keyboard (an editor, say); returning false leaves it to avamux. |
| `IPageTitle` | `PageDetail` goes in the window's title after the page's name (`avamux — avim — notes.md`); raise `PageDetailChanged` when it changes. |
| `IKeyCapturingView` | For a control that wants keys avamux takes everywhere: while the keyboard is inside it, `WantsKey(gesture)` is asked for F6, Shift+F6, Ctrl+Tab, Ctrl+Shift+Tab, Shift+F10 and Menu, and those it wants reach it instead of moving between regions or opening menus. The palette and boss keys are never offered. It can be on any control, not only a page. |

```csharp
context.AddPage(new PluginPage { Id = "startup", Name = "Startup", Icon = "apps", CreateView = () => new StartupView() });
context.AddCommand(new PluginCommand
{
    Name = "startup list", Help = "What starts when you log in.",
    Params = [PluginCommandParam.Switch("all", "Everything, not only what is on.")],
    Run = async args => JsonValue.Create((await ListAsync(args.Flag("all"))).Count),
});
```

A command's first word is its group, and a plugin cannot use one of avamux's own groups (`terminal`, `wiki`…). The
command line learns a plugin's commands from the running app, so `avamux startup /?` explains them like any other.
`Run` is called on a thread pool thread; an `ArgumentException`, `InvalidOperationException` or `KeyNotFoundException`
it throws is shown to the user as the command's error.

### Actions

An action is something the [command palette and which-key](command-palette.md) offer, as they offer avamux's own. It
can ask for a which-key path; it gets it when nothing else has it, or else a free letter beside it, and the user's
`~/avamux.keys.json` can give it any other. `Page` ties it to one of the plugin's pages: `.` in which-key offers it
while that page is in front. `Run` is called on the UI thread.

```csharp
context.AddAction(new PluginAction
{
    Id = "new-connection", Title = "New Connection…", Icon = "database", Keys = "d n", Page = "data",
    Run = () => { ShowNewConnectionDialog(); return Task.CompletedTask; },
});
```

Its full id, for the key file and `avamux action run`, is `plugin.<plugin id>.<action id>`.

### Settings and quitting

A plugin's settings can be a section of its own at the top level of Settings, after avamux's sections, instead of a
panel under Settings → Plugins. Settings' search finds it by its title, the plugin's name and its `Words`. Its keys
are `plugin.<plugin id>.<section id>`.

```csharp
context.AddSettingsSection(new PluginSettingsSection
{
    Id = "avim", Title = "avim", Icon = "code", Words = ["neovim", "font"], CreateView = () => new SettingsView(host),
});
```

A quit check says what would be lost if avamux quit now (unsaved files, a job half done), or null when nothing would.
Before quitting, avamux asks every plugin that is on, and when something would be lost it asks you once, with every
answer and its own question about AI servers still running. `ShowLabel` and `Show` add a button that shows the work
instead of quitting. Switching the plugin off asks too. A check has 3 seconds; one that fails or is slower counts as
nothing to lose, and is logged.

```csharp
context.AddQuitCheck(async () =>
{
    var files = await UnsavedFilesAsync();
    return files.Count == 0 ? null : new PluginQuitCheck("Unsaved changes in avim", files)
    {
        ShowLabel = "Show avim", Show = () => { context.Navigate("avim"); return Task.CompletedTask; },
    };
});
```

### Editors

A plugin can add a kind of editor that avamux's places can use (Settings → Editors), as avim adds Neovim, and it can
ask for an editor for its own text, which is the one the user chose for that place:

```csharp
context.AddEditorProvider(new MyEditorProvider());          // IEditorProvider: Id, Title, Create(EditorRequest)

var editor = context.CreateEditor(new EditorRequest { Place = EditorPlaces.Plugins, Text = chapter, FileType = "md", Title = "Chapter 3" });
page.Children.Add((Control)editor.Control);
editor.SaveRequested += text => File.WriteAllText(path, text);   // Ctrl+S, or Neovim's :w
editor.CloseRequested += how => …;                             // Neovim's :wq, :q!, :cq (EditorClose)
editor.Failed += why => …;                                     // Neovim crashed: editor.Text still has the text
```

`IEmbeddedEditor` has the text (`Text`, `TextChanged`, `SelectedText`, `ReplaceSelection`), `IsModified` and
`MarkSaved`, `IsReadOnly` and `Focus`; `Reload(request)` gives it other text (another file, another type) without
making a new one. Dispose it when done. An editor that is also `IEditorExtras` (avim's) offers more: actions asked for
from inside it (`EditorRequest.Actions`, such as `run` for Ctrl+Enter, handled by `ActionHandler`), its selection as
offsets (`SelectionAsync`, `Select`), scrolling (`ScrollTo`, `ViewMoved`) and words to complete (`Complete`, such as a
database's names). `context.ChosenEditor(place)` says which editor a place uses without making one, for a place that
keeps its own unless another is chosen, as the Data page does. See [Editors](editors.md).

### What the context offers

| Member | What it does |
|---|---|
| `CommandAsync(name, args)`, `RunAsync(argv…)` | Run any avamux command, as the CLI does. |
| `Notify(title, message)`, `Toast(title, message)` | A notification; a small passing message. |
| `Navigate(page)` | Switch page. |
| `GetSetting(path)`, `SetSetting(path, value)` | Read and change settings. |
| `ThemeColor(token)` | A colour of the theme (see [Themes](themes.md#colour-tokens)). |
| `Log(message)` | A line in the app log. |
| `Post(action)` | Run on the UI thread. |
| `PromptAsync`, `ConfirmAsync` | Ask for a line of text, or a yes or no. |
| `ShowWindow(title, content, width, height)` | Show an Avalonia control in a themed window of avamux's. |
| `ShowWindow(title, content, options)` | The same, opened and kept as `PluginWindowOptions` say: without taking the keyboard (`Activate = false`, for a window that opens while a game is played), as a window of its own (`Standalone`), on top (`Topmost`), on a screen away from a rectangle (`AwayFrom`: a full-screen game's), with its size and place remembered under a name (`RememberAs`). The window can be `Raise`d later, with or without the keyboard. |
| `SpeakAsync(text)` | Read text aloud with the [speech](speech.md) engine set, asking to switch speech on first if it is off. |
| `CreateWebView(url, title)` | A web page as an Avalonia control for the plugin's own page or window, with back, forward, reload, home and "open in the browser" above it (as Custom pages show one). |
| `AddAiProviderSetup(config)` | An AI provider of the plugin's own (a kind avamux has, such as `claude-code`, with its own command, model, arguments and environment) for the conversations it starts: not saved, not listed under Settings → AI Chat, gone when the plugin is off. |
| `Ai` | avamux's AI providers: run a prompt to the end (`RunAsync`, with the reply streaming in), open a conversation in AI Chat (`OpenChatAsync`), or show one conversation in a window of its own (`ShowChatWindowAsync`, with the same window options). A chat made with `Owner` set is the plugin's to read aloud: AI Chat does not speak its replies. |
| `Processes` | Programs that end with the plugin: `Processes.Start(psi)` runs one, `Processes.Wrapper` is a script that runs a command among them (for a command avamux starts for you, such as an AI provider's), `List()` shows what runs. See [below](#programs-a-plugin-runs). |
| `PluginId`, `Version`, `WikiDirectory` | Where it is running. |
| `DataDirectory` | A folder for the plugin's own files: `plugin-data/<id>/` in the data folder. |
| `Services` | avamux's own services (`Avamux.Core.AppServices`), for plugins that reference Avamux.Core. This is where [AI Workloads' hooks](ai-workloads.md#for-plugins) are. |

The window and question members are for the UI thread.

### Programs a plugin runs

Programs started with `context.Processes` end with the plugin: when it is switched off or reloaded and when avamux
quits, avamux asks them to end (SIGTERM), waits up to a second and a half, and kills what is left. That includes
whatever they start in turn. On Linux with a systemd user session each one runs in a scope inside a slice of the
plugin's (`avamux_<avamux pid>_<plugin id>.slice`), so a helper that starts in a session of its own, or whose parent
has ended, is still among them; and a small process in that slice ends it when avamux is gone without quitting
(killed, or crashed). Without systemd (macOS, other Linux), avamux follows each program's children instead.

## Installing and managing

**Settings → Plugins** lists every plugin: the built-in ones (AI Actions, Startup, Dock, Ports), those in the plugins folder (each in a
folder of its own, or a single DLL as watch plugins were before), and page plugins from Custom pages. It shows what
each adds, and switches them on and off, reloads them after a rebuild, installs them (Install… copies the DLL and what
it needs into `plugins/<id>/`) and uninstalls them.

Some plugins come with avamux but are not installed until someone wants them, because they bring what few people need:
they are listed under **Ready to install**, with an Install button (`avamux plugin available`, `avamux plugin install
<id>`). [Data](data.md), [MCP tools](mcp.md) and [avim](avim.md) are three. They live in `plugins-available/` beside avamux; installing one copies it into the
plugins folder. When avamux is updated, an installed one is updated with it at the next start (its settings and
data, in `plugin-data/<id>/`, stay).

Switching one off takes what it added away at once. .NET cannot unload an assembly, so its code stays in memory until
avamux restarts; the list says so. Which plugins are off (and which of those that start off were switched on) is kept in `plugins.json` in the data folder.

A plugin folder can describe its plugin in a `plugin.json`:

```json
{ "id": "my-plugin", "name": "My plugin", "assembly": "MyPlugin.dll", "description": "What it does.", "enabledByDefault": false }
```

With `id`, `name` and `assembly` given, the plugin is listed from this file alone, and its DLL is loaded only when it
is switched on: a plugin that is off is not loaded at all and costs nothing. `"enabledByDefault": false` makes it start
off until someone switches it on (for a plugin that starts programs or uses a lot, say); avamux then remembers that it
was switched on. Its `id` must be the `Id` of a plugin in the DLL.

```sh
dotnet build samples/menu-plugin
avamux plugin install samples/menu-plugin/bin/Debug/net10.0/SampleMenuPlugin.dll
avamux plugin list
avamux plugin show sample-menu
avamux plugin disable sample-menu && avamux plugin enable sample-menu
avamux plugin reload sample-menu      # after copying a new build over plugins/sample-menu/
avamux plugin uninstall sample-menu
```

## Keeping your own setup out of avamux

Plugins are also the place for anything specific to your own machines: how your model servers' start scripts are
written, which containers count as AI workloads, what to do after a server starts. avamux has generic hooks for these
(see [AI Workloads](ai-workloads.md#for-plugins)), so a private plugin can carry the details while avamux stays
general.

## Licence

avamux is under the [Mozilla Public License 2.0](../LICENSE), which applies file by file. A plugin in files of its own
is a separate work and can use any licence, including a closed one. Code copied from avamux's files (the samples
included) stays under the MPL in the files it is copied into.
