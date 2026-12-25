// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Dashboard;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Surfaces;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>
/// The settings of the machine on its own screen. It can change them, and allow what others ask for. So it is a part of the security of the machine: only a person at the keyboard or the pointer can answer, and never a
/// program. <see cref="PageState.CanAnswer"/> has the rules.
/// </summary>
/// <remarks>Each source of the <see cref="PageState"/> has a method that waits for its changes, and another one draws the picture after a change, as in the dashboard.</remarks>
internal sealed class SettingsApp
{
    /// <summary>How long a person has to see a question before an answer counts.</summary>
    internal static readonly TimeSpan ReadTime = TimeSpan.FromSeconds(1);

    private const int WheelRows = 3;

    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(1), s_lostDelay = TimeSpan.FromMilliseconds(100);

    private readonly AppSurface _surface;
    private readonly ISettings _settings;
    private readonly TimeProvider _clock;
    private readonly CancellationToken _ended;

    // One change that waits is enough: the next picture shows all of them.
    private readonly Channel<bool> _changes = CreateSignal(), _reloads = CreateSignal();
    private readonly TaskCompletionSource _failure = new(TaskCreationOptions.RunContinuationsAsynchronously); // Of the work beside the loops.
    private readonly Lock _gate = new();
    private PageState _state = new();
    private readonly Dictionary<PageCommand, long> _enabledFrom = []; // Under _gate: the first picture with this answer enabled.
    private long _editorFrom = long.MaxValue; // First picture of the current values in the editor, under _gate.
    private readonly PasswordInput _password = new(); // Under _gate, see Update.

    // Only the loop of the events uses them.
    private PointerEvent? _pointer; // Null when a program has moved it, until a person does.
    private double _wheel;
    private string? _heldKey; // The key that has typed into the present field, as long as it is the last one.
    private CancellationTokenSource _pageEnded = new(); // Ends what follows the page on the screen.

    private SettingsApp(MelodyClient melody, AppSurface surface, TimeProvider clock, CancellationToken ended)
    {
        _surface = surface;
        _settings = melody.Open<ISettings>();
        _clock = clock;
        _ended = ended;
    }

    /// <summary>Runs the app until the display or System wants its end.</summary>
    /// <param name="melody">The services.</param>
    /// <param name="clock">The clock, or <see langword="null"/> for the one of the machine.</param>
    /// <exception cref="OperationCanceledException">System wants the app to end.</exception>
    internal static async Task RunAsync(MelodyClient melody, TimeProvider? clock = null)
    {
        await using AppSurface surface = await AppSurface.CreateAsync(melody, new SurfaceOptions("Settings"));
        using var swapchain = new PixelSwapchain(surface);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(melody.Stopping);
        var app = new SettingsApp(melody, surface, clock ?? TimeProvider.System, ended.Token);
        Task[] parts = [app.ReadEventsAsync(), app.FollowGroupsAsync(), app.FollowProposalsAsync(), app.DrawAsync(swapchain)];

        // The events end when the user closes the page. Everything else ends only with a failure. A change that runs goes on in System, and goes back when it needs a confirmation.
        Task first = await Task.WhenAny([.. parts, app._failure.Task]);
        await ended.CancelAsync();
        await surface.DisposeAsync(); // Ends the wait for the screen.
        await Task.WhenAll(parts).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        lock (app._gate) app._password.Clear();
        await first;
    }

    private async Task DrawAsync(PixelSwapchain swapchain)
    {
        while (true)
        {
            await _changes.Reader.ReadAsync(_ended);
            PixelFrame? frame;
            do frame = await swapchain.BeginAsync();
            while (frame is null); // There was an event, which ReadEventsAsync reads.

            _changes.Reader.TryRead(out _); // This picture shows also what has changed during the wait.
            PageState state = GetState();
            // The resize event can already have been read while we were acquiring this frame.
            SurfaceSize size = _surface.Size;
            if (frame.Width != size.Width || frame.Height != size.Height)
            {
                NotifyChange();
                continue;
            }
            var view = new PageView(state, frame.Width, frame.Height);
            view.Draw(new Canvas(frame.Pixels, frame.Width, frame.Height));
            lock (_gate)
            {
                swapchain.Present();
                if (!state.HasFocus || !view.CanRead || state.Interruptions != _state.Interruptions) continue;
                if (state.Page is EditPage { State: not null } editor)
                {
                    if (_state.Page is not EditPage current || !ReferenceEquals(editor.State, current.State)) continue;
                    _editorFrom = Math.Min(_editorFrom, _surface.LastPresented);
                    // The person can have typed again while this picture was drawn.
                    if (!ReferenceEquals(editor.Texts, current.Texts)) continue;
                }
                if (state.Question is not { } question || !ReferenceEquals(question, _state.Question)) continue;
                foreach (PageButton button in view.Buttons)
                {
                    if (button.IsEnabled && state.CanAnswer(button.Action.Command)) _enabledFrom.TryAdd(button.Action.Command, _surface.LastPresented);
                }
            }
            if (!state.IsReady || state.RowsSeen < view.RowsThrough) Start(GetReadyAsync(state, view));
        }
    }

    /// <summary>Lets the answer to a question count, some time after the screen has begun to show it.</summary>
    /// <param name="shown">The state of the last picture.</param>
    /// <param name="view">The rows in this picture.</param>
    private async Task GetReadyAsync(PageState shown, PageView view)
    {
        if (!await _surface.WaitUntilShownAsync()) return;
        Update(state => state.Saw(shown, view));
        if (shown.IsReady) return;
        await Task.Delay(ReadTime, _clock, _ended);
        Update(state => state.GetReady(shown));
    }

    private async Task FollowGroupsAsync()
    {
        while (true)
        {
            try
            {
                List<SettingsGroup> groups = [];
                while (await _settings.ListAsync(groups.LastOrDefault()?.Name, _ended) is { Length: > 0 } next) groups.AddRange(next);
                Update(state => state with { Groups = state.Groups.AsSpan().SequenceEqual([.. groups]) ? state.Groups : [.. groups], GroupsFault = null });

                // System does not tell when a service comes or goes, so the list is read again when somebody looks at it.
                await _reloads.Reader.ReadAsync(_ended);
            }
            catch (JsonRpcException exception)
            {
                Update(state => state with { Groups = [], GroupsFault = exception.Message });
                await Task.Delay(s_retryDelay, _clock, _ended);
            }
        }
    }

    private async Task FollowProposalsAsync()
    {
        while (true)
        {
            try
            {
                await foreach (SettingsProposal[] proposals in _settings.WatchProposalsAsync(_ended)) Update(state => state.WithProposals(proposals));
            }
            catch (JsonRpcException exception)
            {
                Update(state => state.WithProposals([], exception.Message));
            }
            await Task.Delay(s_retryDelay, _clock, _ended);
        }
    }

    private async Task ReadEventsAsync()
    {
        NotifyChange(); // The first picture.
        await foreach (SurfaceEvent e in _surface.ReadEventsAsync(_ended))
        {
            if (e.CloseRequested is true) return;
            if (e.Resized is not null)
            {
                _pointer = null;
                Update(static state => state.Resize());
            }
            if (e.HasFocus is { } hasFocus)
            {
                _pointer = null;
                Update(state => state.Interrupt() with { HasFocus = hasFocus });
                if (hasFocus) _reloads.Writer.TryWrite(true);
            }
            if (e.IsFromProgram)
            {
                // Its pointer can be over a button, so the next click does not count before a person has moved it.
                if (e.Pointer is not null) _pointer = null;
                Update(static state => state.Interrupt() with { IsProgramTyping = true });
            }
            else if (GetState().HasFocus)
            {
                if (e.Pointer is not null || e.Key is { IsDown: true } || e.Button is { IsDown: true }) Update(static state => state with { IsProgramTyping = false });
                if (e.Pointer is { } pointer) _pointer = pointer;
                if (e.Scroll is { } scroll) OnScroll(scroll);
                if (e.Key is { IsDown: true } key) OnKey(key);
                if (e.Button is { IsDown: true, Button: PointerButton.Left } && FindUnderPointer() is { } action) Run(action);
            }
            PageAction? hovered = FindUnderPointer();
            Update(state => state with { Hovered = hovered });
            _surface.SetCursor(hovered is null ? CursorShape.Arrow : CursorShape.Hand);
        }
    }

    private void OnScroll(ScrollEvent scroll)
    {
        _wheel += scroll.Y * WheelRows;
        int rows = (int)_wheel;
        _wheel -= rows;
        if (rows != 0) ScrollBy(rows);
    }

    private void OnKey(KeyEvent key)
    {
        PageState now = GetState();
        // A held key goes on only in the field where the person has pressed it. It can come from the page before.
        if (!key.IsRepeat) _heldKey = null;
        else if (now.Page is EditPage && key.Key is not (KeyNames.PageDown or KeyNames.PageUp) && key.Key != _heldKey) return;
        if (now is { Page: EditPage page, Selected: { Command: PageCommand.Type, Number: var field } place } && PageContent.Create(now).Actions.Contains(place) && Type(page, field, key)) return;

        // The keyboard goes through the rows of a page when they do something, and scrolls otherwise. A held key cannot choose an answer.
        bool hasRows = Array.Exists(PageContent.Create(now).Lines, static line => line.Action is not null);
        if (key.IsRepeat && key.Key is not (KeyNames.PageDown or KeyNames.PageUp) && ((hasRows && now.Question is not null) || key.Key is not (KeyNames.Down or KeyNames.Up))) return;
        switch (key.Key)
        {
            case KeyNames.Tab:
                Select((key.Modifiers & KeyModifiers.Shift) != 0 ? -1 : 1);
                break;
            case KeyNames.Down when hasRows:
            case KeyNames.Right when !hasRows:
                Select(1);
                break;
            case KeyNames.Up when hasRows:
            case KeyNames.Left when !hasRows:
                Select(-1);
                break;
            case KeyNames.Down:
                ScrollBy(1);
                break;
            case KeyNames.Up:
                ScrollBy(-1);
                break;
            case KeyNames.PageDown:
                ScrollBy(CreateView(GetState()).PageLength);
                break;
            case KeyNames.PageUp:
                ScrollBy(-CreateView(GetState()).PageLength);
                break;

            case KeyNames.Enter or KeyNames.KeypadEnter or KeyNames.Space when GetState() is { Selected: { } selected } state && PageContent.Create(state).Actions.Contains(selected):
                Run(selected);
                break;
            case KeyNames.Escape:
                Run(new PageAction(PageCommand.Back));
                break;
        }
    }

    /// <summary>Lets a key type into a field of the editor.</summary>
    /// <returns><see langword="false"/> when it does something else.</returns>
    private bool Type(EditPage page, int field, KeyEvent key)
    {
        bool isPassword = page.Setting?.Type.Shape == SettingShape.Secret;
        string text = key.Text is { } typed && !typed.Any(char.IsControl) ? typed : string.Empty;
        switch (key.Key)
        {
            case KeyNames.Enter or KeyNames.KeypadEnter:
                int next = field + 1;
                if (!key.IsRepeat) Select(next < (isPassword ? PasswordInput.Fields : page.Texts.Length) ? new PageAction(PageCommand.Type, next) : new PageAction(PageCommand.Save));
                return true;
            case KeyNames.Backspace when isPassword:
                TypePassword(page, field, null);
                return true;
            case KeyNames.Backspace when field < page.Texts.Length && page.Texts[field] is { Length: > 0 } before:
                int count = before.Length > 1 && char.IsSurrogatePair(before[^2], before[^1]) ? 2 : 1;
                TypeText(page, field, key.Key, before[..^count]);
                break;
            case not KeyNames.Backspace when text.Length == 0:
                return false;
            case not KeyNames.Backspace when isPassword:
                TypePassword(page, field, text);
                return true;
            case not KeyNames.Backspace when field < page.Texts.Length && page.Texts[field].Length + text.Length <= SettingEditor.MaxLength:
                TypeText(page, field, key.Key, page.Texts[field] + text);
                break;
        }
        return true;
    }

    /// <summary>Gets whether a key was for what the screen shows. It can have come before the first picture of this editor, or before the one with another account.</summary>
    private bool CanType(PageState state, EditPage page) => ReferenceEquals(page, state.Page) && _surface.ImageAtLastEvent >= _editorFrom;

    /// <summary>Lets a key change a text that is on the screen.</summary>
    /// <param name="page">The editor the key was for.</param>
    /// <param name="field">The number of the field.</param>
    /// <param name="key">The name of the key, which can go on while the person holds it.</param>
    /// <param name="text">The new text of the field.</param>
    private void TypeText(EditPage page, int field, string key, string text) => Update(state =>
    {
        if (!CanType(state, page)) return state;
        _heldKey = key;
        return CreateView(state.WithText(field, text)).Select(new PageAction(PageCommand.Type, field)); // The row can have become longer than the page.
    });

    /// <summary>Lets a key change the password. It does not go on while the person holds it, because nobody sees how often.</summary>
    /// <param name="page">The editor the key was for.</param>
    /// <param name="field">The number of the field.</param>
    /// <param name="text">What the key adds, or <see langword="null"/> to remove the last character.</param>
    private void TypePassword(EditPage page, int field, string? text) => Update(state =>
    {
        // Other settings can have come since the key. Then nothing is chosen any more, and the key is no beginning of another password.
        if (!CanType(state, page) || page.Before is not { } before) return state;
        if (text is null) _password.RemoveLast(field);
        else _password.Add(before, field, text);
        return CreateView(state with { Page = page with { Problem = null } }).Select(new PageAction(PageCommand.Type, field));
    });

    /// <summary>Forgets a password that is not complete, when the person has left the editor, has to look at the screen again, or has not seen the present settings before typing.</summary>
    /// <param name="next">The next state.</param>
    /// <param name="isInterrupted">Whether an app, a program or another size came in between.</param>
    /// <returns>The state in which the page says so. Nothing is chosen, so the rest of what the person types goes nowhere.</returns>
    private PageState ForgetPassword(PageState next, bool isInterrupted)
    {
        _password.Clear();
        if (next.Page is not EditPage page) return next;
        return next.Interrupt() with { Page = page with { Problem = isInterrupted ? "Another app or a program came in between. Type the password again." : PasswordInput.OtherSettings } };
    }

    private void Select(int step) => Update(state => CreateView(state).Select(step));

    private void Select(PageAction action) => Update(state => CreateView(state).Select(action));

    private void ScrollBy(int rows) => Update(state => state with { Scroll = CreateView(state with { Scroll = CreateView(state).Scroll + rows }).Scroll });

    private PageView CreateView(PageState state)
    {
        SurfaceSize size = _surface.Size;
        return new PageView(state, size.Width, size.Height);
    }

    private PageAction? FindUnderPointer() => _pointer is { } pointer ? CreateView(GetState()).Find(pointer.X, pointer.Y) : null;

    /// <summary>Does what a person has chosen. Only the loop of the events calls it, for a key or a click of a person.</summary>
    private void Run(PageAction action)
    {
        _heldKey = null;
        switch (action.Command)
        {
            case PageCommand.Back:
                GoBack();
                break;
            case PageCommand.OpenGroup:
                Open(new GroupPage(action.Name!), selected: null);
                break;
            case PageCommand.OpenEditor when GetState().Page is GroupPage { State: { } values } page && page.Schema?.Root.Find(action.Name!) is { } setting:
                Open(new EditPage(page.Group, setting.Name, setting.Type.Shape) { Schema = page.Schema, Texts = SettingEditor.GetTexts(setting, values) });
                break;
            case PageCommand.Type:
                Select(action);
                break;
            case PageCommand.Choose:
                Update(state => _surface.ImageAtLastEvent < _editorFrom ? state : state.WithText(0, action.Name!) with { Selected = new PageAction(PageCommand.Save) });
                break;
            case PageCommand.Save or PageCommand.Reset:
                Save(action.Command);
                break;
            case PageCommand.OpenQuestion:
                var waiting = new QuestionPage(action.Number);
                CancellationToken pageEnded = Open(waiting);
                Update(static state => state.WithProposals(state.Proposals, state.ProposalsFault)); // It can be gone since the last picture.
                Start(ReadQuestionAsync(waiting, pageEnded));
                break;
            case PageCommand.Allow or PageCommand.Refuse or PageCommand.Keep:
                Answer(action.Command);
                break;
        }
    }

    private void GoBack()
    {
        switch (GetState().Page)
        {
            case ChangePage { HasEnded: false }:
                break; // It is not known yet what the settings are.
            case ChangePage { HasNotBegun: true, Editor: { } editor }:
                Open(editor);
                break;
            case ChangePage { Editor: { } editor }:
                Open(new GroupPage(editor.Group), new PageAction(PageCommand.OpenEditor, Name: editor.Name));
                break;
            case EditPage editor:
                Open(new GroupPage(editor.Group), new PageAction(PageCommand.OpenEditor, Name: editor.Name));
                break;
            default:
                Open(new ListPage());
                _reloads.Writer.TryWrite(true);
                break;
        }
    }

    /// <summary>Goes to an editor. The keyboard is at its first field, or at the value that is chosen.</summary>
    private void Open(EditPage page) => Open(page, page.Texts is [var text] && page.Setting is { } setting && SettingEditor.GetChoices(setting.Type).Length > 0 ? new PageAction(PageCommand.Choose, Name: text) : new PageAction(PageCommand.Type));

    /// <summary>Goes to a page with the values of a group, and follows them as long as it is there.</summary>
    private void Open(ValuesPage page, PageAction? selected)
    {
        CancellationToken pageEnded = Open((Page)(page with { State = null, Fault = null }));
        Update(state => state with { Selected = selected });
        Start(FollowGroupAsync(page.Group, pageEnded));
    }

    /// <summary>Goes to a page. What has followed the one before ends.</summary>
    /// <returns>A token for what follows this page.</returns>
    private CancellationToken Open(Page page)
    {
        _pageEnded.Cancel();
        _pageEnded.Dispose();
        _pageEnded = CancellationTokenSource.CreateLinkedTokenSource(_ended);
        Update(state => state.Show(page));
        return _pageEnded.Token;
    }

    /// <summary>Gives the answer of the person to the question on the screen, when it counts. The question is gone from the page at the same moment, so there is one answer at most.</summary>
    private void Answer(PageCommand command)
    {
        string id = CreateId();
        Page? answered = null;
        Update(state =>
        {
            if (!Counts(state, command)) return state;
            answered = state.Page;
            return (command, state.Page) switch
            {
                (PageCommand.Allow, QuestionPage { Question: { } question }) => state.Show(new ChangePage(id, question.Proposal.Group, question.Proposal.Risk)),
                (PageCommand.Refuse, QuestionPage page) => state.Show(page with { IsRefused = true }),
                (PageCommand.Keep, ChangePage page) => state.Show(page with { IsConfirmed = true }),
                _ => state,
            };
        });
        switch (answered)
        {
            case QuestionPage { Question: { } question } when command == PageCommand.Allow:
                // System refuses when another change has this number now, or when the settings are not those of the question.
                Start(FollowChangeAsync(id, BeginAsync(id, () => _settings.AllowAsync(question.Proposal.Number, question.View, id, _ended))));
                break;
            case QuestionPage { Question: { } question }:
                Start(RefuseAsync(question));
                break;
            case ChangePage change:
                Start(ConfirmAsync(change.Id));
                break;
        }
    }

    /// <summary>Gets whether an answer counts. Only an update of the state calls it, because the input can have waited in the queue while the button became enabled.</summary>
    private bool Counts(PageState state, PageCommand command) => state.CanAnswer(command) && _enabledFrom.TryGetValue(command, out long first) && _surface.ImageAtLastEvent >= first;

    private static string CreateId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Changes the setting of the editor for the person at the machine. When something is wrong with the value, the editor says so and stays.</summary>
    private void Save(PageCommand command)
    {
        string id = CreateId();
        SettingsRequest? request = null;
        string path = string.Empty;
        string? password = null;
        Update(state =>
        {
            if (!Counts(state, command) || state.Page is not EditPage { Before: { } before, Setting: { } setting } page) return state;
            path = page.Path;
            SettingEdit? edit = new(path, SettingEditKind.Reset);
            if (command == PageCommand.Save)
            {
                bool isPassword = setting.Type.Shape == SettingShape.Secret;
                (int Field, string Text)? problem = !isPassword ? SettingEditor.FindProblem(setting, page.Texts, out edit) : _password.FindProblem(setting.Type, before) is { } wrong ? (0, wrong) : null;
                if (problem is var (field, text))
                {
                    if (isPassword) _password.Clear();
                    PageAction first = SettingEditor.GetChoices(setting.Type).Length > 0 ? new(PageCommand.Choose, Name: page.Texts[0]) : new(PageCommand.Type, field);
                    return CreateView(state with { Page = page with { Problem = text } }).Select(first);
                }
                if (isPassword) password = _password.Take();
            }
            request = new SettingsRequest(id, page.Group, before.View, password is null ? [edit!] : []);
            return state.Show(new ChangePage(id, page.Group, state.GetRisk(page).ToString()) { Editor = page with { Problem = null } });
        });
        if (request is null) return;
        _pageEnded.Cancel();
        Task<bool> begun = password is not null ? SetPasswordAsync(request, path, password) : BeginAsync(id, () => _settings.ChangeAsync(request, _ended));
        Start(FollowChangeAsync(id, begun));
    }

    /// <summary>Sends a password that a person has typed. Nothing else has its text, and only as long as the request runs.</summary>
    private Task<bool> SetPasswordAsync(SettingsRequest request, string path, string text) =>
        BeginAsync(request.Id, () => _settings.SetPasswordsAsync(new PasswordsRequest(request.Id, request.Group, request.View, [], [new SettingPassword(path, text)]), _ended));

    /// <summary>Follows the values of a group while its page is on the screen.</summary>
    private async Task FollowGroupAsync(string group, CancellationToken pageEnded)
    {
        while (true)
        {
            try
            {
                await foreach (SettingsState values in _settings.WatchAsync(group, pageEnded))
                {
                    // A service update can change the schema without ending the watch. Read the view first so a later change makes the request stale.
                    SettingsSchema? schema = ReadSchema(await _settings.DescribeAsync(group, pageEnded));
                    Show(page => page with { Schema = schema, State = values, Fault = null });
                }
            }
            catch (JsonRpcException exception)
            {
                // Also when another service has the group now.
                Show(page => page with { Schema = null, State = null, Fault = exception.Message });
            }
            await Task.Delay(s_retryDelay, _clock, pageEnded);
        }

        void Show(Func<ValuesPage, ValuesPage> change) => Update(state => pageEnded.IsCancellationRequested || state.Page is not ValuesPage page ? state : state with { Page = change(page) });

        static SettingsSchema? ReadSchema(string text)
        {
            try
            {
                using JsonDocument schema = JsonDocument.Parse(text);
                return SettingsSchema.Parse(schema.RootElement);
            }
            catch (InvalidDataException)
            {
                return null; // It is from a later version of Melody.
            }
        }
    }

    private async Task ReadQuestionAsync(QuestionPage waiting, CancellationToken pageEnded)
    {
        SettingsQuestion? question = null;
        string? fault = null;
        try
        {
            question = await _settings.GetProposalAsync(waiting.Number, pageEnded);
        }
        catch (JsonRpcException exception)
        {
            fault = exception.Message;
        }
        Update(state => state.WithQuestion(waiting, question, fault));
    }

    /// <summary>Sends a request for a change until System has answered it.</summary>
    /// <param name="id">The id of the change.</param>
    /// <param name="send">Sends the request, always the same one.</param>
    /// <returns>Whether the change has begun. Otherwise the page says why not.</returns>
    private async Task<bool> BeginAsync(string id, Func<Task<SettingProblem[]>> send)
    {
        bool canHaveBegun = false;
        while (true)
        {
            try
            {
                SettingProblem[] problems = await send();
                if (problems.Length == 0) return true;
                Update(state => state.WithChange(id, page => page with { Fault = string.Join('\n', problems.AsEnumerable()) }));
                return false;
            }
            catch (JsonRpcException exception)
            {
                // When the answer is lost, the same request comes again. System knows it by its id, so it never begins a second change.
                canHaveBegun |= IsLost(exception) && exception.MayHaveRun;
                if (!canHaveBegun || !IsLost(exception))
                {
                    Update(state => state.WithChange(id, page => page with { Fault = exception.Message, CanHaveBegun = canHaveBegun }));
                    return false;
                }
            }
            await Task.Delay(s_lostDelay, _ended);
        }
    }

    private async Task RefuseAsync(SettingsQuestion question)
    {
        string? fault = null;
        try
        {
            await _settings.RefuseAsync(question.Proposal.Number, question.View, _ended);
        }
        catch (JsonRpcException exception)
        {
            fault = exception.Message;
        }
        Update(state => state.Page is not QuestionPage { IsRefused: true } page || !ReferenceEquals(page.Question, question)
            ? state : state.Show(fault is null ? new ListPage() : page with { Fault = fault, IsRefused = false }));
    }

    /// <summary>Tells System that the new settings work. It decides whether this comes in time, and the change tells it then.</summary>
    private async Task ConfirmAsync(string id)
    {
        while (GetState().Page is ChangePage { HasEnded: false, Change.NeedsConfirmation: true, SecondsLeft: > 0 } page && page.Id == id)
        {
            try
            {
                await _settings.ConfirmAsync(id, _ended);
                return;
            }
            catch (JsonRpcException exception) when (IsLost(exception))
            {
                await Task.Delay(s_lostDelay, _ended);
            }
            catch (JsonRpcException)
            {
                return;
            }
        }
    }

    /// <summary>Follows a change until System says how it has ended.</summary>
    /// <param name="id">The id of the change.</param>
    /// <param name="begun">Tells whether it begins. It is not the request itself, which can have a password.</param>
    private async Task FollowChangeAsync(string id, Task<bool> begun)
    {
        if (!await begun) return;
        CancellationTokenSource? step = null;
        try
        {
            while (true)
            {
                try
                {
                    await foreach (SettingsChange change in _settings.WatchChangeAsync(id, _ended))
                    {
                        if (step is not null) await step.CancelAsync();
                        step?.Dispose();
                        step = CancellationTokenSource.CreateLinkedTokenSource(_ended);
                        Update(state => state.WithChange(id, page => page with { Change = change, SecondsLeft = change.SecondsLeft }));
                        if (change.SecondsLeft is { } seconds) Start(CountAsync(id, seconds, step.Token));
                        if (change.Result != SettingsResult.Running) return;
                    }
                }
                catch (JsonRpcException exception) when (IsLost(exception))
                {
                    // The change goes on without a connection.
                }
                catch (JsonRpcException exception)
                {
                    Update(state => state.WithChange(id, page => page with { Fault = exception.Message, CanHaveBegun = true }));
                    return;
                }
                await Task.Delay(s_retryDelay, _clock, _ended);
            }
        }
        finally
        {
            step?.Cancel();
            step?.Dispose();
        }
    }

    /// <summary>Counts the seconds of a step down. It begins a little later than the one of System, so the time is over in System when it is over here.</summary>
    private async Task CountAsync(string id, int seconds, CancellationToken stepEnded)
    {
        long start = _clock.GetTimestamp();
        for (int left = seconds - 1; left >= 0; left--)
        {
            TimeSpan wait = TimeSpan.FromSeconds(seconds - left) - _clock.GetElapsedTime(start);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, _clock, stepEnded);
            Update(state => stepEnded.IsCancellationRequested ? state : state.WithChange(id, page => page with { SecondsLeft = left }));
        }
    }

    private static bool IsLost(JsonRpcException exception) => exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded or JsonRpcErrorCodes.Exhausted;

    /// <summary>Lets something run beside the loops until its end or the end of the app. It handles the errors of System itself, and another one ends the app.</summary>
    private void Start(Task work)
    {
        _ = ObserveAsync();

        async Task ObserveAsync()
        {
            await work.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (work.IsFaulted) _failure.TrySetException(work.Exception.InnerExceptions);
        }
    }

    private PageState GetState()
    {
        lock (_gate) return _state;
    }

    /// <summary>Goes to the next state. This is the only way to one, so each of them also decides about a password that is not complete.</summary>
    private void Update(Func<PageState, PageState> change)
    {
        lock (_gate)
        {
            PageState next = change(_state);
            if (next == _state) return;
            bool isInterrupted = next.Interruptions != _state.Interruptions;
            if (_password.HasText && (isInterrupted || _password.IsForOther(next.Question as SettingsState))) next = ForgetPassword(next, isInterrupted);
            if (next.Page is EditPage editor && _state.Page is EditPage previous)
            {
                if (!ReferenceEquals(editor.State, previous.State))
                {
                    _editorFrom = long.MaxValue;
                    next = next with { Scroll = 0, RowsSeen = 0, ReadToEnd = null };
                    if (next.Selected?.Command is PageCommand.Save or PageCommand.Reset) next = next with { Selected = null };
                }
                if (!ReferenceEquals(editor.Texts, previous.Texts)) _enabledFrom.Clear();
            }
            if (next.Interruptions != _state.Interruptions) _editorFrom = long.MaxValue;
            if (!ReferenceEquals(next.Question, _state.Question) || next.Interruptions != _state.Interruptions) _enabledFrom.Clear();
            _state = next;
        }
        NotifyChange();
    }

    private void NotifyChange() => _changes.Writer.TryWrite(true);

    private static Channel<bool> CreateSignal() => Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
}
