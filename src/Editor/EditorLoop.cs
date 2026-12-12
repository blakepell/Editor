/*
 * @project  : ApexGate nEdit
 * @website  : https://www.apexgate.net
 * @license  : MIT
 */

using NEdit.Commands;
using NEdit.Memory;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace NEdit.Editor
{
    /// <summary>
    /// Processes terminal input and dispatches commands to an <see cref="EditorSession"/>.
    /// </summary>
    internal sealed class EditorLoop
    {
        /// <summary>
        /// Maps file extensions to the shell command template and working directory behavior.
        /// </summary>
        private static readonly Dictionary<string, (string Command, bool UseFileDirectory)> FileRunners = new(StringComparer.OrdinalIgnoreCase)
        {
            [".ps1"] = ("pwsh.exe \"{file}\"", false),
            [".c"] = ("make", true),
        };

        /// <summary>
        /// Caches the binary-vs-text classification for each file path so <see cref="IsBinaryFile"/>
        /// does not re-read bytes on every grep keypress.
        /// </summary>
        private static readonly Dictionary<string, bool> BinaryFileCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The time to wait for more queued input during a key burst before painting, so a paste
        /// that the terminal delivers in several chunks renders once at the end.
        /// </summary>
        private const int PasteGraceMilliseconds = 15;

        private readonly EditorSession _session;
        private readonly Renderer _renderer;
        private readonly AppSettings _appSettings;
        private readonly EditorCommandCatalog _commandCatalog;
        private readonly EditorCommandContext _commandContext;
        private ConsoleKeyInfo? _chordPrefix;

        /// <summary>
        /// Initializes a new instance of the <see cref="EditorLoop"/> class.
        /// </summary>
        /// <param name="session">The editor session to mutate.</param>
        /// <param name="renderer">The renderer used to update the terminal.</param>
        /// <param name="commandCatalog">The command catalog shared with the renderer.</param>
        public EditorLoop(EditorSession session, Renderer renderer, EditorCommandCatalog commandCatalog)
        {
            _session = session;
            _renderer = renderer;
            _appSettings = AppServices.GetRequiredService<AppSettings>();
            _commandCatalog = commandCatalog;
            _commandContext = new EditorCommandContext(_session);
        }

        /// <summary>
        /// Runs the editor input loop until the session exits.
        /// </summary>
        public void Run()
        {
            _renderer.Render(_session);
            TerminalSize lastSize = _session.Console.Size;

            while (_session.Running)
            {
                // Poll for keypresses so resize events can be detected between keystrokes.
                while (!_session.Console.KeyAvailable)
                {
                    Thread.Sleep(_appSettings.Options.KeyboardPollingInterval);
                    TerminalSize current = _session.Console.Size;
                    if (current != lastSize)
                    {
                        lastSize = current;
                        _renderer.Render(_session);
                    }
                }

                if (!_session.Running)
                {
                    break;
                }

                ProcessInputBurst(_session.Console.ReadKey());
                _session.EnsureCursorVisible();
                _renderer.Render(_session);
                lastSize = _session.Console.Size;
            }

            _session.EndTypingGroup();
        }

        /// <summary>
        /// Processes a key and every key already queued behind it before the next render.
        /// </summary>
        /// <param name="first">The key that started the burst.</param>
        /// <remarks>
        /// Terminals deliver pasted text as a rapid stream of individual key events. Plain text keys
        /// (printable characters, Enter, and Tab after the first character) are accumulated and inserted
        /// as a single edit, so a large paste costs one document insertion, one undo record, and one
        /// screen paint instead of one of each per character.
        /// </remarks>
        private void ProcessInputBurst(ConsoleKeyInfo first)
        {
            var text = new StringBuilder();
            ConsoleKeyInfo? pending = first;
            int processed = 0;

            while (pending is { } key)
            {
                pending = null;
                processed++;

                if (_chordPrefix is null && TryGetTextInput(key, text.Length > 0, out string? value))
                {
                    text.Append(value);
                }
                else
                {
                    FlushTextInput(text);
                    HandleKey(key);
                }

                if (_session.Running && TryReadQueuedKey(processed > 1, out ConsoleKeyInfo next))
                {
                    pending = next;
                }
            }

            FlushTextInput(text);
        }

        /// <summary>
        /// Inserts accumulated burst text into the document and clears the accumulator.
        /// </summary>
        /// <param name="text">The accumulated text.</param>
        private void FlushTextInput(StringBuilder text)
        {
            if (text.Length == 0)
            {
                return;
            }

            _session.ClearStatus();
            _session.InsertTypedText(text.ToString());
            text.Clear();
        }

        /// <summary>
        /// Reads the next queued key, waiting briefly during a burst so a paste that arrives in
        /// several chunks is still painted once at the end.
        /// </summary>
        /// <param name="inBurst"><see langword="true" /> when more than one key has been processed in this burst.</param>
        /// <param name="key">The key that was read.</param>
        /// <returns><see langword="true" /> if a key was read; otherwise, <see langword="false" />.</returns>
        private bool TryReadQueuedKey(bool inBurst, out ConsoleKeyInfo key)
        {
            if (!_session.Console.KeyAvailable && inBurst)
            {
                long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * PasteGraceMilliseconds / 1000;
                while (!_session.Console.KeyAvailable && Stopwatch.GetTimestamp() < deadline)
                {
                    Thread.Sleep(1);
                }
            }

            if (_session.Console.KeyAvailable)
            {
                key = _session.Console.ReadKey();
                return true;
            }

            key = default;
            return false;
        }

        /// <summary>
        /// Determines whether a key is plain text input that can be batched with neighboring keys.
        /// </summary>
        /// <param name="key">The key to inspect.</param>
        /// <param name="midBurst"><see langword="true" /> when text has already been accumulated.</param>
        /// <param name="value">The text the key contributes.</param>
        /// <returns><see langword="true" /> if the key is batchable text; otherwise, <see langword="false" />.</returns>
        private bool TryGetTextInput(ConsoleKeyInfo key, bool midBurst, [NotNullWhen(true)] out string? value)
        {
            value = null;

            if (key.Key is ConsoleKey.Enter)
            {
                // Keep '\r' and '\n' distinct so a pasted CRLF pair collapses into one line break on insert.
                value = key.KeyChar == '\n' ? "\n" : "\r";
                return true;
            }

            // A leading Tab may indent a multi-line selection, so only batch it after text has started.
            if (key.Key is ConsoleKey.Tab && midBurst && (key.Modifiers & ConsoleModifiers.Shift) == 0)
            {
                value = new string(' ', _session.Options.TabSize);
                return true;
            }

            if ((key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0 && !char.IsControl(key.KeyChar))
            {
                value = key.KeyChar.ToString();
                return true;
            }

            return false;
        }

        private void HandleKey(ConsoleKeyInfo key)
        {
            if (_chordPrefix.HasValue)
            {
                ConsoleKeyInfo leader = _chordPrefix.Value;
                _chordPrefix = null;
                _session.ClearStatus();
                HandleChordKey(leader, key);
                return;
            }

            _session.ClearStatus();

            if (IsCtrlKey(key, ConsoleKey.Home))
            {
                _session.FileStart();
            }
            else if (IsCtrlKey(key, ConsoleKey.End))
            {
                _session.FileEnd();
            }
            else if (key.Key is ConsoleKey.LeftArrow)
            {
                _session.MoveLeft(IsShift(key));
            }
            else if (key.Key is ConsoleKey.RightArrow)
            {
                _session.MoveRight(IsShift(key));
            }
            else if (key.Key is ConsoleKey.UpArrow)
            {
                if (IsCtrlKey(key, ConsoleKey.UpArrow))
                {
                    _session.MoveLineUp();
                }
                else
                {
                    _session.MoveUp(IsShift(key));
                }
            }
            else if (key.Key is ConsoleKey.DownArrow)
            {
                if (IsCtrlKey(key, ConsoleKey.DownArrow))
                {
                    _session.MoveLineDown();
                }
                else
                {
                    _session.MoveDown(IsShift(key));
                }
            }
            else if (key.Key is ConsoleKey.PageUp)
            {
                _session.PageUp();
            }
            else if (key.Key is ConsoleKey.PageDown)
            {
                _session.PageDown();
            }
            else if (key.Key is ConsoleKey.Home)
            {
                _session.Home();
            }
            else if (key.Key is ConsoleKey.End)
            {
                _session.End();
            }
            else if (key.Key is ConsoleKey.Backspace)
            {
                _session.Backspace();
            }
            else if (key.Key is ConsoleKey.Delete)
            {
                _session.Delete();
            }
            else if (key.Key is ConsoleKey.Enter)
            {
                _session.Enter();
            }
            else if (key.Key is ConsoleKey.Tab && IsShift(key))
            {
                _session.ShiftTab();
            }
            else if (key.Key is ConsoleKey.Tab)
            {
                _session.Tab();
            }
            else if (key.Key is ConsoleKey.F5)
            {
                RunCurrentFile();
            }
            else if (key.Key is >= ConsoleKey.F1 and <= ConsoleKey.F12 && (key.Modifiers & ConsoleModifiers.Control) != 0)
            {
                SetBookmark((int)key.Key - (int)ConsoleKey.F1 + 1);
            }
            else if (key.Key is >= ConsoleKey.F1 and <= ConsoleKey.F12 && (key.Modifiers & ConsoleModifiers.Shift) != 0)
            {
                GoToBookmark((int)key.Key - (int)ConsoleKey.F1 + 1);
            }
            else if (IsCtrl(key, 'B'))
            {
                ShowBookmarks();
            }
            else if (IsCtrl(key, 'T'))
            {
                ShowCommandPalette();
            }
            else if (IsCtrl(key, 'M'))
            {
                RunMake(null);
            }
            else if (IsCtrl(key, 'A'))
            {
                _session.SelectAll();
            }
            else if (IsCtrl(key, 'G'))
            {
                ShowGrepSearch();
            }
            else if (IsCtrl(key, 'X'))
            {
                Exit();
            }
            else if (IsCtrl(key, 'N'))
            {
                NewDocument();
            }
            else if (IsCtrlAlt(key, 'O'))
            {
                ShowRecentFiles();
            }
            else if (IsCtrl(key, 'O'))
            {
                OpenFile();
            }
            else if (IsCtrlAlt(key, 'S'))
            {
                Save();
            }
            else if (IsCtrl(key, 'R'))
            {
                InsertFile();
            }
            else if (IsCtrl(key, 'L'))
            {
                _session.ToggleLineNumbers();
            }
            else if (IsCtrl(key, 'W') || IsCtrl(key, 'F'))
            {
                Search();
            }
            else if (key.KeyChar == 28 || IsCtrl(key, 'H'))
            {
                Replace();
            }
            else if (IsCtrl(key, 'K'))
            {
                _chordPrefix = key;
                _session.SetStatus("^K-");
            }
            else if (IsCtrl(key, 'P'))
            {
                _session.Paste();
            }
            else if (key.KeyChar == 30)
            {
                _session.ToggleSelection();
            }
            else if (IsCtrl(key, 'C'))
            {
                _session.Copy();
            }
            else if (key.KeyChar == 31)
            {
                GoToLine();
            }
            else if (IsCtrlAlt(key, 'Z'))
            {
                _session.Redo();
            }
            else if (IsCtrl(key, 'Z'))
            {
                _session.Undo();
            }
            else if (IsAlt(key, '\\'))
            {
                _session.FileStart();
            }
            else if (IsAlt(key, '/'))
            {
                _session.FileEnd();
            }
            else if (!char.IsControl(key.KeyChar))
            {
                _session.InsertPrintable(key.KeyChar);
            }
        }

        private void HandleChordKey(ConsoleKeyInfo leader, ConsoleKeyInfo key)
        {
            if (IsCtrl(leader, 'K'))
            {
                if (IsCtrl(key, 'C'))
                {
                    _session.CommentLines();
                }
                else if (IsCtrl(key, 'U'))
                {
                    _session.UncommentLines();
                }
                else if (IsCtrl(key, 'K'))
                {
                    _session.Cut();
                }
                else
                {
                    _session.SetStatus("Unknown chord sequence", alert: true);
                }
            }
        }

        private void Exit()
        {
            _session.EndTypingGroup();
            if (!ConfirmSaveModifiedBuffer())
            {
                return;
            }

            _session.Running = false;
        }

        private void NewDocument()
        {
            _session.EndTypingGroup();
            if (!ConfirmSaveModifiedBuffer())
            {
                return;
            }

            _session.NewDocument();
        }

        private bool ConfirmSaveModifiedBuffer()
        {
            if (!_session.Document.Modified)
            {
                return true;
            }

            YesNoCancel answer = PromptYesNoCancel("Save modified buffer?");
            if (answer is YesNoCancel.Cancel)
            {
                _session.SetStatus("Cancelled");
                return false;
            }

            return answer is not YesNoCancel.Yes || Save();
        }

        private bool Save()
        {
            _session.EndTypingGroup();

            // If the file already has a known path, save silently without prompting.
            if (_session.Document.FilePath is not null)
            {
                return _session.Save();
            }

            // New or unsaved buffer — prompt for a filename.
            string currentName = _session.SuggestedSavePath ?? string.Empty;
            string? fileName = Prompt("File Name to Write", currentName, allowEmpty: false);
            if (fileName is null)
            {
                _session.SetStatus("Cancelled");
                return false;
            }

            return _session.Save(fileName);
        }

        private void InsertFile()
        {
            string? fileName = Prompt("File to Insert", string.Empty, allowEmpty: false);
            if (fileName is null)
            {
                _session.SetStatus("Cancelled");
                return;
            }

            _session.InsertFile(fileName);
        }

        private void Search()
        {
            string? needle = Prompt("Search", _session.LastSearch ?? string.Empty, allowEmpty: false);
            if (needle is null)
            {
                _session.SetStatus("Cancelled");
                return;
            }

            _session.Search(needle);
        }

        private void Replace()
        {
            string? needle = Prompt("Search to replace", _session.LastSearch ?? string.Empty, allowEmpty: false);
            if (needle is null)
            {
                _session.SetStatus("Cancelled");
                return;
            }

            string? replacement = Prompt("Replace with", string.Empty, allowEmpty: true);
            if (replacement is null)
            {
                _session.SetStatus("Cancelled");
                return;
            }

            _ = _session.ReplaceAll(needle, replacement);
        }

        private void GoToLine()
        {
            string? answer = Prompt("Enter line,column", $"{_session.Cursor.Line + 1},{_session.Cursor.Column + 1}", allowEmpty: false);
            if (answer is null)
            {
                _session.SetStatus("Cancelled");
                return;
            }

            string[] pieces = answer.Split(',', ':');
            if (pieces.Length > 0 && int.TryParse(pieces[0], out int line))
            {
                int column = 1;
                if (pieces.Length > 1)
                {
                    _ = int.TryParse(pieces[1], out column);
                }

                _session.MoveTo(Math.Max(0, line - 1), Math.Max(0, column - 1));
            }
        }

        private void ShowGrepSearch()
        {
            _session.EndTypingGroup();
            string rawInput = string.Empty;
            int cursor = 0;
            int selectedIndex = 0;
            string? searchTerm;
            string filePattern = "*";
            IReadOnlyList<GrepResult> results = [];
            bool pendingSearch = false;
            long lastInputTime = 0;
            int debounceMs = _appSettings.Options.GrepDebounceMs;

            void RefreshResults()
            {
                ParsedCommand parsed = CommandLineParser.Parse(rawInput);
                searchTerm = parsed.GetPositional(0) ?? string.Empty;
                filePattern = parsed.GetPositional(1) ?? "*";
                selectedIndex = 0;
                results = GetGrepResults(Directory.GetCurrentDirectory(), searchTerm, filePattern);
            }

            _renderer.RenderGrepSearch(_session, rawInput, cursor, results, selectedIndex, filePattern);

            while (true)
            {
                // Poll for keypresses so the debounce timer can fire between strokes.
                while (!_session.Console.KeyAvailable)
                {
                    Thread.Sleep(_appSettings.Options.KeyboardPollingInterval);

                    if (pendingSearch && Stopwatch.GetElapsedTime(lastInputTime).TotalMilliseconds >= debounceMs)
                    {
                        RefreshResults();
                        pendingSearch = false;
                        _renderer.RenderGrepSearch(_session, rawInput, cursor, results, selectedIndex, filePattern);
                    }
                }

                ConsoleKeyInfo key = _session.Console.ReadKey();

                if (key.Key is ConsoleKey.Escape || IsCtrl(key, 'C'))
                {
                    _session.SetStatus("Cancelled");
                    return;
                }

                if (key.Key is ConsoleKey.Enter)
                {
                    if (results.Count == 0)
                    {
                        continue;
                    }

                    GrepResult selected = results[selectedIndex];
                    if (!ConfirmSaveModifiedBuffer())
                    {
                        return;
                    }

                    _session.OpenFile(selected.FilePath);
                    TrackRecentFile(Path.GetFullPath(selected.FilePath));
                    _session.MoveTo(selected.LineNumber - 1, 0);
                    return;
                }

                bool inputChanged = false;

                if (key.Key is ConsoleKey.UpArrow)
                {
                    selectedIndex = Math.Max(0, selectedIndex - 1);
                }
                else if (key.Key is ConsoleKey.DownArrow)
                {
                    selectedIndex = Math.Min(Math.Max(0, results.Count - 1), selectedIndex + 1);
                }
                else if (key.Key is ConsoleKey.PageUp)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Max(0, selectedIndex - pageSize);
                }
                else if (key.Key is ConsoleKey.PageDown)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Min(Math.Max(0, results.Count - 1), selectedIndex + pageSize);
                }
                else if (key.Key is ConsoleKey.Home)
                {
                    cursor = 0;
                }
                else if (key.Key is ConsoleKey.End)
                {
                    cursor = rawInput.Length;
                }
                else if (key.Key is ConsoleKey.LeftArrow)
                {
                    cursor = Math.Max(0, cursor - 1);
                }
                else if (key.Key is ConsoleKey.RightArrow)
                {
                    cursor = Math.Min(rawInput.Length, cursor + 1);
                }
                else if (key.Key is ConsoleKey.Backspace && cursor > 0)
                {
                    rawInput = rawInput.Remove(cursor - 1, 1);
                    cursor--;
                    inputChanged = true;
                }
                else if (key.Key is ConsoleKey.Delete && cursor < rawInput.Length)
                {
                    rawInput = rawInput.Remove(cursor, 1);
                    inputChanged = true;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    rawInput = rawInput.Insert(cursor, key.KeyChar.ToString());
                    cursor++;
                    inputChanged = true;
                }

                if (inputChanged)
                {
                    lastInputTime = Stopwatch.GetTimestamp();
                    pendingSearch = true;
                }

                _renderer.RenderGrepSearch(_session, rawInput, cursor, results, selectedIndex, filePattern);
            }
        }

        private static IReadOnlyList<GrepResult> GetGrepResults(string dir, string query, string filePattern = "*")
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return [];
            }

            string pattern = string.IsNullOrWhiteSpace(filePattern) ? "*" : filePattern;
            var results = new List<GrepResult>();
            try
            {
                foreach (string file in Directory.GetFiles(dir, pattern))
                {
                    string fileName = Path.GetFileName(file);
                    try
                    {
                        if (IsBinaryFile(file))
                        {
                            continue;
                        }

                        string[] lines = File.ReadAllLines(file);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                            {
                                results.Add(new GrepResult(file, fileName, i + 1, lines[i]));
                            }
                        }
                    }
                    catch
                    {
                        // Skip files that cannot be read (binary, locked, etc.)
                    }
                }
            }
            catch
            {
                // Skip if the directory cannot be enumerated.
            }

            return results;
        }

        /// <summary>
        /// Returns <see langword="true" /> if the file appears to be binary based on the presence
        /// of null bytes in the first 512 bytes of the file.
        /// </summary>
        private static bool IsBinaryFile(string path)
        {
            if (BinaryFileCache.TryGetValue(path, out bool cached))
            {
                return cached;
            }

            bool result;
            try
            {
                Span<byte> buffer = stackalloc byte[512];
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                int read = stream.Read(buffer);
                result = buffer[..read].Contains((byte)0);
            }
            catch
            {
                result = true;
            }

            BinaryFileCache[path] = result;
            return result;
        }


        private void ShowCommandPalette()
        {
            _session.EndTypingGroup();
            string query = string.Empty;
            int cursor = 0;
            int selectedIndex = 0;

            while (true)
            {
                IReadOnlyList<EditorCommand> matches = _commandCatalog.Filter(query);
                if (selectedIndex >= matches.Count)
                {
                    selectedIndex = Math.Max(0, matches.Count - 1);
                }

                _renderer.RenderCommandPalette(_session, query, cursor, matches, selectedIndex, _commandContext);
                ConsoleKeyInfo key = _session.Console.ReadKey();

                if (key.Key is ConsoleKey.Escape || IsCtrl(key, 'C'))
                {
                    _session.SetStatus("Cancelled");
                    return;
                }

                if (key.Key is ConsoleKey.Enter)
                {
                    ExecuteSelectedCommand(matches, selectedIndex, query);
                    return;
                }

                if (key.Key is ConsoleKey.UpArrow)
                {
                    selectedIndex = Math.Max(0, selectedIndex - 1);
                }
                else if (key.Key is ConsoleKey.DownArrow)
                {
                    selectedIndex = Math.Min(Math.Max(0, matches.Count - 1), selectedIndex + 1);
                }
                else if (key.Key is ConsoleKey.PageUp)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Max(0, selectedIndex - pageSize);
                }
                else if (key.Key is ConsoleKey.PageDown)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Min(Math.Max(0, matches.Count - 1), selectedIndex + pageSize);
                }
                else if (key.Key is ConsoleKey.Home)
                {
                    cursor = 0;
                }
                else if (key.Key is ConsoleKey.End)
                {
                    cursor = query.Length;
                }
                else if (key.Key is ConsoleKey.LeftArrow)
                {
                    cursor = Math.Max(0, cursor - 1);
                }
                else if (key.Key is ConsoleKey.RightArrow)
                {
                    cursor = Math.Min(query.Length, cursor + 1);
                }
                else if (key.Key is ConsoleKey.Backspace && cursor > 0)
                {
                    query = query.Remove(cursor - 1, 1);
                    cursor--;
                    selectedIndex = 0;
                }
                else if (key.Key is ConsoleKey.Delete && cursor < query.Length)
                {
                    query = query.Remove(cursor, 1);
                    selectedIndex = 0;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    query = query.Insert(cursor, key.KeyChar.ToString());
                    cursor++;
                    selectedIndex = 0;
                }
            }
        }

        private void ExecuteSelectedCommand(IReadOnlyList<EditorCommand> matches, int selectedIndex, string query)
        {
            if (matches.Count == 0)
            {
                _session.SetStatus("No command matches", alert: true);
                return;
            }

            EditorCommand command = matches[Math.Clamp(selectedIndex, 0, matches.Count - 1)];
            if (!command.CanExecute(_commandContext))
            {
                _session.SetStatus($"{command.Name} is not available", alert: true);
                return;
            }

            if (command.UseFilePicker)
            {
                OpenFile();
                return;
            }

            if (command.UseNewDocument)
            {
                NewDocument();
                return;
            }

            if (command.UseSearch)
            {
                Search();
                return;
            }

            if (command.UseReplace)
            {
                Replace();
                return;
            }

            if (command.UseSave)
            {
                Save();
                return;
            }

            if (command.UseExit)
            {
                Exit();
                return;
            }

            if (command.UseGrep)
            {
                ShowGrepSearch();
                return;
            }

            if (command.UseRunFile)
            {
                RunCurrentFile();
                return;
            }

            if (command.UseMake)
            {
                RunMake(_commandCatalog.ParseAliasArgument(command, query));
                return;
            }

            if (command.UseOpenRecentFiles)
            {
                ShowRecentFiles();
                return;
            }

            if (command.UseBookmarks)
            {
                ShowBookmarks();
                return;
            }

            // Extract the argument provided inline via alias (e.g. "cd c:\temp" → "c:\temp").
            string? argument = _commandCatalog.ParseAliasArgument(command, query);

            // If the command requires an argument and none was supplied via alias, prompt for it.
            if (command.ArgumentPrompt is not null && string.IsNullOrWhiteSpace(argument))
            {
                argument = Prompt(command.ArgumentPrompt, string.Empty, allowEmpty: false);
                if (argument is null)
                {
                    _session.SetStatus("Cancelled");
                    return;
                }
            }

            EditorCommandContext context = argument is not null
                ? _commandContext with { Argument = argument }
                : _commandContext;

            command.Execute(context);
        }

        private void OpenFile()
        {
            string browserDir = Directory.GetCurrentDirectory();
            string query = string.Empty;
            int cursor = 0;
            int selectedIndex = 0;

            while (true)
            {
                IReadOnlyList<FileEntry> entries = GetFileEntries(browserDir, query);
                if (selectedIndex >= entries.Count)
                {
                    selectedIndex = Math.Max(0, entries.Count - 1);
                }

                _renderer.RenderFileBrowser(_session, query, cursor, entries, selectedIndex, browserDir);
                ConsoleKeyInfo key = _session.Console.ReadKey();

                if (key.Key is ConsoleKey.Escape || IsCtrl(key, 'C'))
                {
                    _session.SetStatus("Cancelled");
                    return;
                }

                if (key.Key is ConsoleKey.Enter)
                {
                    if (entries.Count == 0)
                    {
                        continue;
                    }

                    FileEntry selected = entries[selectedIndex];
                    if (selected.IsDirectory)
                    {
                        browserDir = Path.GetFullPath(Path.Combine(browserDir, selected.Name));
                        query = string.Empty;
                        cursor = 0;
                        selectedIndex = 0;
                    }
                    else
                    {
                        string path = Path.GetFullPath(Path.Combine(browserDir, selected.Name));
                        if (!ConfirmSaveModifiedBuffer())
                        {
                            return;
                        }

                        _session.OpenFile(path);
                        TrackRecentFile(path);

                        if (_appSettings.Options.OpenFileChangesWorkingDirectory)
                        {
                            string? fileDir = Path.GetDirectoryName(path);
                            if (!string.IsNullOrEmpty(fileDir))
                            {
                                Directory.SetCurrentDirectory(fileDir);
                            }
                        }

                        return;
                    }
                }
                else if (key.Key is ConsoleKey.UpArrow)
                {
                    selectedIndex = Math.Max(0, selectedIndex - 1);
                }
                else if (key.Key is ConsoleKey.DownArrow)
                {
                    selectedIndex = Math.Min(Math.Max(0, entries.Count - 1), selectedIndex + 1);
                }
                else if (key.Key is ConsoleKey.Backspace)
                {
                    if (cursor > 0)
                    {
                        query = query.Remove(cursor - 1, 1);
                        cursor--;
                        selectedIndex = 0;
                    }
                    else
                    {
                        string? parent = Path.GetDirectoryName(browserDir);
                        if (parent is not null)
                        {
                            browserDir = parent;
                            selectedIndex = 0;
                        }
                    }
                }
                else if (key.Key is ConsoleKey.Delete && cursor < query.Length)
                {
                    query = query.Remove(cursor, 1);
                    selectedIndex = 0;
                }
                else if (key.Key is ConsoleKey.LeftArrow)
                {
                    cursor = Math.Max(0, cursor - 1);
                }
                else if (key.Key is ConsoleKey.RightArrow)
                {
                    cursor = Math.Min(query.Length, cursor + 1);
                }
                else if (key.Key is ConsoleKey.Home)
                {
                    cursor = 0;
                }
                else if (key.Key is ConsoleKey.End)
                {
                    cursor = query.Length;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    query = query.Insert(cursor, key.KeyChar.ToString());
                    cursor++;
                    selectedIndex = 0;
                }
            }
        }

        private static IReadOnlyList<FileEntry> GetFileEntries(string dir, string filter)
        {
            try
            {
                IEnumerable<FileEntry> dirs = Directory.GetDirectories(dir)
                    .Select(d => new FileEntry(Path.GetFileName(d) ?? d, true));
                IEnumerable<FileEntry> files = Directory.GetFiles(dir)
                    .Select(f => new FileEntry(Path.GetFileName(f) ?? f, false));

                IEnumerable<FileEntry> all = dirs.Concat(files);
                if (!string.IsNullOrWhiteSpace(filter))
                {
                    all = all.Where(e => e.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
                }

                return all
                    .OrderBy(e => !e.IsDirectory)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch
            {
                return [];
            }
        }

        private void RunCurrentFile()
        {
            _session.EndTypingGroup();

            string? filePath = _session.Document.FilePath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                _session.SetStatus("Save the file first before running.", alert: true);
                return;
            }

            string ext = Path.GetExtension(filePath);
            if (!FileRunners.TryGetValue(ext, out var runner))
            {
                _session.SetStatus($"No runner registered for {(string.IsNullOrEmpty(ext) ? "this file type" : ext + " files")}.", alert: true);
                return;
            }

            if (_session.Document.Modified)
            {
                YesNoCancel answer = PromptYesNoCancel("Save before running?");
                if (answer is YesNoCancel.Cancel)
                {
                    _session.SetStatus("Cancelled");
                    return;
                }

                if (answer is YesNoCancel.Yes && !Save())
                {
                    return;
                }
            }

            string command = runner.Command.Replace("{file}", filePath);
            string? workingDir = runner.UseFileDirectory ? Path.GetDirectoryName(filePath) : null;

            _session.Console.LeaveEditorMode();

            int exitCode = -1;
            try
            {
                var psi = new ProcessStartInfo { UseShellExecute = false };

                if (workingDir is not null)
                {
                    psi.WorkingDirectory = workingDir;
                }

                if (OperatingSystem.IsWindows())
                {
                    psi.FileName = "cmd.exe";
                    psi.Arguments = "/c " + command;
                }
                else
                {
                    psi.FileName = "/bin/sh";
                    psi.Arguments = "-c " + command;
                }

                using Process? process = Process.Start(psi);
                if (process is not null)
                {
                    process.WaitForExit();
                    exitCode = process.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine($"Error: {ex.Message}");
            }

            Console.WriteLine();
            Console.Write(exitCode == 0
                ? "Completed (exit 0). Press any key to return to editor..."
                : $"Exit code {exitCode}. Press any key to return to editor...");
            Console.ReadKey(intercept: true);

            _session.Console.EnterEditorMode();
            _session.SetStatus(
                exitCode == 0 ? $"Run: {Path.GetFileName(filePath)}" : $"Run: {Path.GetFileName(filePath)} (exit {exitCode})",
                alert: exitCode != 0);
        }

        private void TrackRecentFile(string path)
        {
            _appSettings.RecentFiles.Remove(path);
            _appSettings.RecentFiles.Add(path);
        }

        private IReadOnlyList<string> GetRecentFilePaths(string filter)
        {
            IEnumerable<string> paths = _appSettings.RecentFiles.Reverse();
            if (!string.IsNullOrWhiteSpace(filter))
            {
                paths = paths.Where(p => p.Contains(filter, StringComparison.OrdinalIgnoreCase));
            }

            return paths.ToArray();
        }

        private void ShowRecentFiles()
        {
            _session.EndTypingGroup();
            string query = string.Empty;
            int cursor = 0;
            int selectedIndex = 0;

            while (true)
            {
                IReadOnlyList<string> paths = GetRecentFilePaths(query);
                if (selectedIndex >= paths.Count)
                {
                    selectedIndex = Math.Max(0, paths.Count - 1);
                }

                _renderer.RenderRecentFiles(_session, query, cursor, paths, selectedIndex);
                ConsoleKeyInfo key = _session.Console.ReadKey();

                if (key.Key is ConsoleKey.Escape || IsCtrl(key, 'C'))
                {
                    _session.SetStatus("Cancelled");
                    return;
                }

                if (key.Key is ConsoleKey.Enter)
                {
                    if (paths.Count == 0)
                    {
                        continue;
                    }

                    string path = paths[selectedIndex];
                    if (!ConfirmSaveModifiedBuffer())
                    {
                        return;
                    }

                    _session.OpenFile(path);
                    TrackRecentFile(path);

                    if (_appSettings.Options.OpenFileChangesWorkingDirectory)
                    {
                        string? fileDir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(fileDir))
                        {
                            Directory.SetCurrentDirectory(fileDir);
                        }
                    }

                    return;
                }

                if (key.Key is ConsoleKey.UpArrow)
                {
                    selectedIndex = Math.Max(0, selectedIndex - 1);
                }
                else if (key.Key is ConsoleKey.DownArrow)
                {
                    selectedIndex = Math.Min(Math.Max(0, paths.Count - 1), selectedIndex + 1);
                }
                else if (key.Key is ConsoleKey.PageUp)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Max(0, selectedIndex - pageSize);
                }
                else if (key.Key is ConsoleKey.PageDown)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Min(Math.Max(0, paths.Count - 1), selectedIndex + pageSize);
                }
                else if (key.Key is ConsoleKey.Home)
                {
                    cursor = 0;
                }
                else if (key.Key is ConsoleKey.End)
                {
                    cursor = query.Length;
                }
                else if (key.Key is ConsoleKey.LeftArrow)
                {
                    cursor = Math.Max(0, cursor - 1);
                }
                else if (key.Key is ConsoleKey.RightArrow)
                {
                    cursor = Math.Min(query.Length, cursor + 1);
                }
                else if (key.Key is ConsoleKey.Backspace && cursor > 0)
                {
                    query = query.Remove(cursor - 1, 1);
                    cursor--;
                    selectedIndex = 0;
                }
                else if (key.Key is ConsoleKey.Delete && cursor < query.Length)
                {
                    query = query.Remove(cursor, 1);
                    selectedIndex = 0;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    query = query.Insert(cursor, key.KeyChar.ToString());
                    cursor++;
                    selectedIndex = 0;
                }
            }
        }

        private void SetBookmark(int n)
        {
            _session.EndTypingGroup();

            string? filePath = _session.Document.FilePath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                _session.SetStatus($"Cannot set Ctrl+F{n}: file has not been saved yet.", alert: true);
                return;
            }

            var bookmark = new Bookmark($"Ctrl+F{n}", Path.GetFullPath(filePath), _session.Cursor.Line);
            _appSettings.Bookmarks[n] = bookmark;
            _session.SetStatusSuccess($"Bookmark Ctrl+F{n} set — {Path.GetFileName(filePath)}, line {_session.Cursor.Line + 1}");
        }

        private void GoToBookmark(int n)
        {
            _session.EndTypingGroup();

            if (!_appSettings.Bookmarks.TryGetValue(n, out Bookmark bookmark))
            {
                _session.SetStatus($"No bookmark set for Ctrl+F{n}.", alert: true);
                return;
            }

            if (!File.Exists(bookmark.FilePath))
            {
                _session.SetStatus($"Bookmark Ctrl+F{n}: file not found — {bookmark.FilePath}", alert: true);
                return;
            }

            if (!string.Equals(_session.Document.FilePath, bookmark.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                if (!ConfirmSaveModifiedBuffer())
                {
                    return;
                }

                _session.OpenFile(bookmark.FilePath);
                TrackRecentFile(bookmark.FilePath);
            }

            int line = Math.Clamp(bookmark.LineNumber, 0, Math.Max(0, _session.Document.LineCount - 1));
            _session.MoveTo(line, 0);
            _session.SetStatusSuccess($"Bookmark Ctrl+F{n} — {Path.GetFileName(bookmark.FilePath)}, line {line + 1}");
        }

        private IReadOnlyList<(int Key, Bookmark Bookmark)> GetFilteredBookmarks(string filter)
        {
            IEnumerable<KeyValuePair<int, Bookmark>> entries = _appSettings.Bookmarks
                .OrderBy(kv => kv.Key);

            if (!string.IsNullOrWhiteSpace(filter))
            {
                entries = entries.Where(kv =>
                    kv.Value.FilePath.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(kv.Value.FilePath).Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    $"Ctrl+F{kv.Key}".Contains(filter, StringComparison.OrdinalIgnoreCase));
            }

            return entries.Select(kv => (kv.Key, kv.Value)).ToArray();
        }

        private void ShowBookmarks()
        {
            _session.EndTypingGroup();
            string query = string.Empty;
            int cursor = 0;
            int selectedIndex = 0;

            while (true)
            {
                IReadOnlyList<(int Key, Bookmark Bookmark)> bookmarks = GetFilteredBookmarks(query);
                if (selectedIndex >= bookmarks.Count)
                {
                    selectedIndex = Math.Max(0, bookmarks.Count - 1);
                }

                _renderer.RenderBookmarks(_session, query, cursor, bookmarks, selectedIndex);
                ConsoleKeyInfo key = _session.Console.ReadKey();

                if (key.Key is ConsoleKey.Escape || IsCtrl(key, 'C'))
                {
                    _session.SetStatus("Cancelled");
                    return;
                }

                if (key.Key is ConsoleKey.Enter)
                {
                    if (bookmarks.Count == 0)
                    {
                        continue;
                    }

                    var (_, bm) = bookmarks[selectedIndex];
                    _session.SetStatus(string.Empty);

                    if (!File.Exists(bm.FilePath))
                    {
                        _session.SetStatus($"File not found: {bm.FilePath}", alert: true);
                        return;
                    }

                    if (!string.Equals(_session.Document.FilePath, bm.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ConfirmSaveModifiedBuffer())
                        {
                            return;
                        }

                        _session.OpenFile(bm.FilePath);
                        TrackRecentFile(bm.FilePath);

                        if (_appSettings.Options.OpenFileChangesWorkingDirectory)
                        {
                            string? fileDir = Path.GetDirectoryName(bm.FilePath);
                            if (!string.IsNullOrEmpty(fileDir))
                            {
                                Directory.SetCurrentDirectory(fileDir);
                            }
                        }
                    }

                    int line = Math.Clamp(bm.LineNumber, 0, Math.Max(0, _session.Document.LineCount - 1));
                    _session.MoveTo(line, 0);
                    _session.SetStatusSuccess($"Navigated to {Path.GetFileName(bm.FilePath)}, line {line + 1}");
                    return;
                }

                if (key.Key is ConsoleKey.UpArrow)
                {
                    selectedIndex = Math.Max(0, selectedIndex - 1);
                }
                else if (key.Key is ConsoleKey.DownArrow)
                {
                    selectedIndex = Math.Min(Math.Max(0, bookmarks.Count - 1), selectedIndex + 1);
                }
                else if (key.Key is ConsoleKey.PageUp)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Max(0, selectedIndex - pageSize);
                }
                else if (key.Key is ConsoleKey.PageDown)
                {
                    int pageSize = Math.Max(1, _session.Layout.StatusRow - _session.Layout.EditorTop - 2);
                    selectedIndex = Math.Min(Math.Max(0, bookmarks.Count - 1), selectedIndex + pageSize);
                }
                else if (key.Key is ConsoleKey.Home)
                {
                    cursor = 0;
                }
                else if (key.Key is ConsoleKey.End)
                {
                    cursor = query.Length;
                }
                else if (key.Key is ConsoleKey.LeftArrow)
                {
                    cursor = Math.Max(0, cursor - 1);
                }
                else if (key.Key is ConsoleKey.RightArrow)
                {
                    cursor = Math.Min(query.Length, cursor + 1);
                }
                else if (key.Key is ConsoleKey.Backspace && cursor > 0)
                {
                    query = query.Remove(cursor - 1, 1);
                    cursor--;
                    selectedIndex = 0;
                }
                else if (key.Key is ConsoleKey.Delete && cursor < query.Length)
                {
                    query = query.Remove(cursor, 1);
                    selectedIndex = 0;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    query = query.Insert(cursor, key.KeyChar.ToString());
                    cursor++;
                    selectedIndex = 0;
                }
            }
        }

        private void RunMake(string? targets)
        {
            _session.EndTypingGroup();

            if (!EditorCommandCatalog.MakefileExists())
            {
                _session.SetStatus("No makefile found in the current directory.", alert: true);
                return;
            }

            string args = string.IsNullOrWhiteSpace(targets) ? string.Empty : targets.Trim();
            string command = string.IsNullOrWhiteSpace(args) ? "make" : $"make {args}";

            _session.Console.LeaveEditorMode();

            int exitCode = -1;
            try
            {
                var psi = new ProcessStartInfo
                {
                    UseShellExecute = false,
                    WorkingDirectory = Directory.GetCurrentDirectory()
                };

                if (OperatingSystem.IsWindows())
                {
                    psi.FileName = "cmd.exe";
                    psi.Arguments = "/c " + command;
                }
                else
                {
                    psi.FileName = "/bin/sh";
                    psi.Arguments = "-c " + command;
                }

                using Process? process = Process.Start(psi);
                if (process is not null)
                {
                    process.WaitForExit();
                    exitCode = process.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine($"Error: {ex.Message}");
            }

            Console.WriteLine();
            Console.Write(exitCode == 0
                ? "Make succeeded (exit 0). Press any key to return to editor..."
                : $"Make failed (exit {exitCode}). Press any key to return to editor...");
            Console.ReadKey(intercept: true);

            _session.Console.EnterEditorMode();

            if (exitCode == 0)
            {
                _session.SetStatusSuccess(string.IsNullOrWhiteSpace(args) ? "Make: succeeded" : $"Make {args}: succeeded");
            }
            else
            {
                _session.SetStatus(
                    string.IsNullOrWhiteSpace(args) ? $"Make: failed (exit {exitCode})" : $"Make {args}: failed (exit {exitCode})",
                    alert: true);
            }
        }

        private string? Prompt(string label, string initial, bool allowEmpty)
        {
            _session.EndTypingGroup();
            string input = initial;
            int cursor = input.Length;

            while (true)
            {
                DrawPrompt(label, input, cursor);
                ConsoleKeyInfo key = _session.Console.ReadKey();

                if (key.Key is ConsoleKey.Escape || IsCtrl(key, 'C'))
                {
                    return null;
                }

                if (key.Key is ConsoleKey.Enter)
                {
                    return allowEmpty || input.Length > 0 ? input : null;
                }

                if (key.Key is ConsoleKey.LeftArrow)
                {
                    cursor = Math.Max(0, cursor - 1);
                }
                else if (key.Key is ConsoleKey.RightArrow)
                {
                    cursor = Math.Min(input.Length, cursor + 1);
                }
                else if (key.Key is ConsoleKey.Home)
                {
                    cursor = 0;
                }
                else if (key.Key is ConsoleKey.End)
                {
                    cursor = input.Length;
                }
                else if (key.Key is ConsoleKey.Backspace && cursor > 0)
                {
                    input = input.Remove(cursor - 1, 1);
                    cursor--;
                }
                else if (key.Key is ConsoleKey.Delete && cursor < input.Length)
                {
                    input = input.Remove(cursor, 1);
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    input = input.Insert(cursor, key.KeyChar.ToString());
                    cursor++;
                }
            }
        }

        private YesNoCancel PromptYesNoCancel(string message)
        {
            while (true)
            {
                DrawPrompt($"{message} [Y]es/[N]o/[C]ancel", string.Empty, 0);
                ConsoleKeyInfo key = _session.Console.ReadKey();
                char ch = char.ToUpperInvariant(key.KeyChar);
                if (ch == 'Y')
                {
                    return YesNoCancel.Yes;
                }

                if (ch == 'N')
                {
                    return YesNoCancel.No;
                }

                if (ch == 'C' || key.Key is ConsoleKey.Escape)
                {
                    return YesNoCancel.Cancel;
                }
            }
        }

        private void DrawPrompt(string label, string input, int cursor)
        {
            int row = _session.Layout.StatusRow;
            int columns = _session.Console.Size.Columns;
            string prefix = $"{label}: ";
            string text = prefix + input;
            if (text.Length > columns)
            {
                int keep = Math.Max(0, columns - prefix.Length);
                input = input.Length <= keep ? input : input[^keep..];
                text = prefix + input;
                cursor = Math.Min(input.Length, cursor);
            }

            _session.Console.WriteAt(row, 0, text.PadRight(columns), ConsoleStyle.Status);
            _session.Console.MoveCursor(row, Math.Min(columns - 1, prefix.Length + cursor));
        }

        private static bool IsCtrl(ConsoleKeyInfo key, char letter)
        {
            char upper = char.ToUpperInvariant(letter);
            return key.KeyChar == upper - '@' || ((key.Modifiers & ConsoleModifiers.Control) != 0 && key.Key.ToString().Equals(upper.ToString(), StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsCtrlKey(ConsoleKeyInfo key, ConsoleKey consoleKey)
        {
            return key.Key == consoleKey && (key.Modifiers & ConsoleModifiers.Control) != 0;
        }

        private static bool IsCtrlAlt(ConsoleKeyInfo key, char letter)
        {
            return (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == (ConsoleModifiers.Control | ConsoleModifiers.Alt)
                && key.Key.ToString().Equals(char.ToUpperInvariant(letter).ToString(), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAlt(ConsoleKeyInfo key, char value)
        {
            return (key.Modifiers & ConsoleModifiers.Alt) != 0 && char.ToUpperInvariant(key.KeyChar) == char.ToUpperInvariant(value);
        }

        private static bool IsShift(ConsoleKeyInfo key)
        {
            return (key.Modifiers & ConsoleModifiers.Shift) != 0;
        }

        private enum YesNoCancel
        {
            /// <summary>
            /// Indicates an affirmative answer.
            /// </summary>
            Yes,

            /// <summary>
            /// Indicates a negative answer.
            /// </summary>
            No,

            /// <summary>
            /// Indicates that the prompt was cancelled.
            /// </summary>
            Cancel
        }
    }
}
