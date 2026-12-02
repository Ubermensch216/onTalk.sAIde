using System.Windows;
using System.Windows.Controls;
using OnTalk.Sidecar.Automation;
using OnTalk.Sidecar.Core;

namespace OnTalk.Sidecar.App;

public partial class PanelWindow
{
    private HomePane? _homePane;
    private NotesPane? _notesPane;
    private PeoplePane? _peoplePane;
    private string? _peoplePaneKey;
    private ChatPane? _chatPane;
    private string? _chatPaneKey;
    private ConversationsPane? _conversationsPane;
    private string _conversationsSaved = "";
    private void ApplyCurrentContext(WatchSnapshot snapshot)
    {
        if (_store is null || snapshot.AccountCandidate != _store.LoginId) return;
        var current = snapshot.ForTarget(_dockedTo);
        if (current is null)
        {
            _context = null;
            _contextViewKey = null;
            ShowEmpty("현재 온톡 창의 작업을 확인하는 중입니다. 다른 창의 쪽지는 표시하지 않습니다.");
            return;
        }
        var context = current.Context;
        if (context.Surface != OnTalkSurface.Main)
        {
            _manualMenu = MainMenu.Unknown;
            _manualMenuWindow = IntPtr.Zero;
            MenuPicker.SelectedIndex = 0;
        }
        _context = current;
        if (context.Surface == OnTalkSurface.Main && context.Menu != MainMenu.Unknown)
        {
            _manualMenu = MainMenu.Unknown;
            _manualMenuWindow = IntPtr.Zero;
            MenuPicker.SelectedIndex = 0;
        }
        if (context.Surface == OnTalkSurface.Main && context.Menu == MainMenu.Unknown && _manualMenuWindow == current.Hwnd)
            context = context with { Menu = _manualMenu };
        if (context.Menu == MainMenu.Excluded) context = context with { Surface = OnTalkSurface.Excluded };
        var key = $"{current.SessionId}:{context.Surface}:{context.Menu}:{context.ComposeKind}";
        var changed = key != _contextViewKey;
        if (changed)
        {
            ShowEmpty("");
            _contextViewKey = key;
        }
        var guide = SidecarPolicy.Describe(context);
        SetStoreButtons(context.Surface != OnTalkSurface.Login);
        WindowSubtitle.Text = guide.Title;
        ComposeButton.ToolTip = "새 쪽지";
        // 머리 영역에는 메뉴를 읽지 못했을 때 직접 고르는 선택기만 남는다.
        var pickMenu = current.Context is { Surface: OnTalkSurface.Main, Menu: MainMenu.Unknown };
        ManualMenuPanel.Visibility = pickMenu ? Visibility.Visible : Visibility.Collapsed;
        ContextHeader.Visibility = pickMenu ? Visibility.Visible : Visibility.Collapsed;
        MenuPicker.IsEnabled = current.Context.Menu == MainMenu.Unknown;

        if (context.Surface == OnTalkSurface.NoteRead)
        {
            var note = snapshot.Notes.FirstOrDefault(n => n.Hwnd == current.Hwnd && n.SessionId == current.SessionId)?.Content.Note;
            if (note is not null) ShowNote(note, _saved.GetValueOrDefault(current.Hwnd));
            else
            {
                ShowEmpty("현재 쪽지의 내용을 읽지 못했습니다. 온톡 화면 구성을 확인하세요.");
            }
            return;
        }
        if (context.Surface == OnTalkSurface.NoteCompose)
        {
            var state = snapshot.Notes.FirstOrDefault(n => n.Hwnd == current.Hwnd && n.SessionId == current.SessionId)?.Content.Compose;
            if (state is null) { ShowEmpty("작성창을 끝까지 읽지 못해 편집·반영을 제공하지 않습니다."); return; }
            var slot = ContextDrafts.Slot(current.SessionId, context.ComposeKind);
            if (!_composePanes.TryGetValue(slot, out var pane))
            {
                pane = new NoteComposePane(_store, _writer, current.Hwnd, current.SessionId, context.ComposeKind, state);
                _composePanes.Add(slot, pane);
            }
            if (!ReferenceEquals(_activePane, pane)) _activePane?.SetActive(false);
            _activePane = pane;
            pane.Refresh(state);
            pane.SetActive(true);
            ComposeHost.Content = pane;
            EmptyState.Visibility = ContextView.Visibility = NoteView.Visibility = Visibility.Collapsed;
            ComposeHost.Visibility = Visibility.Visible;
            return;
        }

        _activePane?.SetActive(false);
        if (context.Surface == OnTalkSurface.Chat)
        {
            if (current.Chat is not { } chat) { ShowEmpty("현재 대화 텍스트를 읽지 못했습니다."); return; }
            if (_chatPane is null || _chatPaneKey != key)
            {
                _chatPane?.Dispose();
                // 제품 입력 요소를 실제 확인할 때까지 입력 비교/반영은 노출하지 않는다. 답변 초안 복사를 제공한다.
                _chatPane = new ChatPane(_store, _analyzer, _writer, current.SessionId, chat, () => { UpdateFooter(); _tasksWindow?.Reload(); });
                _chatPaneKey = key;
            }
            _chatPane.Refresh(chat); _chatPane.SetActive(true);
            ChatHost.Content = _chatPane; ChatHost.Visibility = Visibility.Visible;
            EmptyState.Visibility = NoteView.Visibility = ComposeHost.Visibility = PeopleHost.Visibility = ContextView.Visibility = Visibility.Collapsed;
            return;
        }
        _chatPane?.SetActive(false);
        if (context.Surface == OnTalkSurface.Main && context.Menu == MainMenu.Conversations)
        {
            _conversationsPane ??= new ConversationsPane();
            _conversationsPane.Refresh(current.Conversations);
            // Home의 ‘최근 대화’가 이 목록을 쓸 수 있도록 마지막으로 읽은 대화방 목록을 보관한다. 같은 목록은 다시 쓰지 않는다.
            var listed = string.Join("; ", current.Conversations.Select(i => i.Key + "|" + i.Label.Replace('\n', ' ')));
            if (current.Conversations.Count > 0 && listed != _conversationsSaved)
            {
                _store.SaveHomeConversations(current.Conversations, DateTimeOffset.Now);
                _conversationsSaved = listed;
            }
            ChatHost.Content = _conversationsPane; ChatHost.Visibility = Visibility.Visible;
            EmptyState.Visibility = NoteView.Visibility = ComposeHost.Visibility = PeopleHost.Visibility = ContextView.Visibility = Visibility.Collapsed;
            return;
        }
        if (context.Surface == OnTalkSurface.Main && context.Menu == MainMenu.Friends)
        {
            _homePane ??= new HomePane(_store, () => OnOpenTasks(this, new RoutedEventArgs()), preparation => OpenCompose(null, preparation: preparation));
            _homePane.Refresh(current.People ?? new PeopleSnapshot(MainMenu.Friends, [], [], [], DateTimeOffset.Now));
            _homePane.SetActive(true);
            PeopleHost.Content = _homePane;
            EmptyState.Visibility = NoteView.Visibility = ComposeHost.Visibility = ChatHost.Visibility = ContextView.Visibility = Visibility.Collapsed;
            PeopleHost.Visibility = Visibility.Visible;
            ContextHeader.Visibility = Visibility.Collapsed;
            return;
        }
        if (context.Surface == OnTalkSurface.Main && context.Menu == MainMenu.Organization)
        {
            if (_peoplePane is null || _peoplePaneKey != key)
            {
                _peoplePane?.Dispose();
                _peoplePane = new PeoplePane(
                    preparation => OpenCompose(null, preparation: preparation),
                    preparation => OpenChannelsWithPeople(preparation));
                _peoplePaneKey = key;
            }
            var peopleSnapshot = current.People ?? new PeopleSnapshot(context.Menu, [], [], [], DateTimeOffset.Now);
            if (peopleSnapshot.People.Count > 0)
            {
                _latestOrgPeople = peopleSnapshot.People;
                var sig = string.Join("|", peopleSnapshot.People.Select(p => p.DisplayIdentity));
                if (sig != _orgCacheSignature)
                {
                    _orgCacheSignature = sig;
                    _store.MergeOrgCache(peopleSnapshot.People, peopleSnapshot.ObservedAt);
                }
            }
            _peoplePane.Refresh(peopleSnapshot);
            _peoplePane.SetActive(true);
            PeopleHost.Content = _peoplePane;
            EmptyState.Visibility = NoteView.Visibility = ComposeHost.Visibility = ContextView.Visibility = Visibility.Collapsed;
            PeopleHost.Visibility = Visibility.Visible;
            return;
        }
        if (context.Surface == OnTalkSurface.Main && context.Menu == MainMenu.Notes)
        {
            _notesPane ??= new NotesPane(_store, () => OpenCompose(null));
            _notesPane.SetActive(true);
            PeopleHost.Content = _notesPane;
            EmptyState.Visibility = NoteView.Visibility = ComposeHost.Visibility = ChatHost.Visibility = ContextView.Visibility = Visibility.Collapsed;
            PeopleHost.Visibility = Visibility.Visible;
            return;
        }
        PeopleHost.Visibility = Visibility.Collapsed;
        ChatHost.Visibility = Visibility.Collapsed;
        EmptyState.Visibility = NoteView.Visibility = ComposeHost.Visibility = Visibility.Collapsed;
        ContextView.Visibility = Visibility.Visible;
        ContextPurpose.Text = guide.Purpose;
        ContextTools.Text = guide.Tools;
        ContextScope.Text = guide.Scope;
        ContextPrimary.Visibility = Visibility.Collapsed;
        ContextSearch.Visibility = context.Surface == OnTalkSurface.Main ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnManualMenuChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_context?.Context is not { Surface: OnTalkSurface.Main, Menu: MainMenu.Unknown } ||
            MenuPicker.SelectedItem is not ComboBoxItem { Tag: string tag } || !Enum.TryParse<MainMenu>(tag, out var menu)) return;
        _manualMenu = menu;
        _manualMenuWindow = _dockedTo;
        if (_latestSnapshot is { } latest) ApplyCurrentContext(latest);
    }

    private void OnContextPrimary(object sender, RoutedEventArgs e) => OpenCompose(null);
}
