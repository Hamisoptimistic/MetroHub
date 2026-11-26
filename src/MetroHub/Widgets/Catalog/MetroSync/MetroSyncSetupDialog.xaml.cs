using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MetroHub.Core.Services;
using MetroHub.Presentation.Dialogs;
using MetroHub.Widgets.Catalog.MetroSync.Services;

namespace MetroHub.Widgets.Catalog.MetroSync;

/// <summary>
/// Setup wizard for MetroSync inheriting MetroDialog with Token entry,
/// 6-digit PIN pairing wait, and Manual User ID entry states.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle manages disposable fields via OnClosed.")]
public sealed partial class MetroSyncSetupDialog : MetroDialog
{
    private enum SetupVisualState
    {
        Intro,
        TokenEntry,
        PollingWait,
        ManualEntry
    }

    private readonly MetroSyncWidgetViewModel? _viewModel;
    private readonly MetroSyncSecurity _security;
    private readonly MetroSyncPairingService _pairingService;
    private readonly CancellationTokenSource _dialogCts = new();

    private HttpClient? _ownedClient;
    private TelegramHttpTransport? _transport;
    private CancellationTokenSource? _pollingCts;
    private TelegramBotUser? _botUser;
    private byte[]? _botAvatarBytes;
    private string? _currentBotToken;
    private string? _activePin;
    private SetupVisualState _currentState = SetupVisualState.Intro;
    private bool _isClosed;
    private bool _isSubmittingManual;

    /// <summary>
    /// Preserves dialog state when MetroHub deactivates or minimizes (e.g. when opening Telegram deep links).
    /// </summary>
    public override bool DismissOnDeactivate => false;

    public MetroSyncSetupDialog()
        : this(null, null, null)
    {
    }

    public MetroSyncSetupDialog(
        MetroSyncWidgetViewModel? viewModel = null,
        MetroSyncSecurity? security = null,
        MetroSyncPairingService? pairingService = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _security = security ?? MetroSyncSecurity.Default;
        _pairingService = pairingService ?? new MetroSyncPairingService(_security);

        PollingProgressRing.IsVisibleChanged += (s, e) =>
        {
            if (PollingProgressRing.IsVisible && _currentState == SetupVisualState.PollingWait)
            {
                PollingProgressRing.IsIndeterminate = false;
                PollingProgressRing.IsIndeterminate = true;
            }
        };

        SetVisualState(SetupVisualState.Intro);
    }

    public static bool Show(Window? owner, MetroSyncWidgetViewModel? viewModel = null)
    {
        var parentWindow = owner ?? Application.Current?.MainWindow;
        var dlg = new MetroSyncSetupDialog(viewModel)
        {
            Owner = parentWindow
        };
        return dlg.ShowDialog() == true;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _isClosed = true;
        try
        {
            _dialogCts.Cancel();
            _dialogCts.Dispose();
        }
        catch (ObjectDisposedException ex)
        {
            Safe.Ignore(ex, "MetroSyncSetupDialog.DisposeDialogCts");
        }
        CancelPolling();
        _ownedClient?.Dispose();
        _ownedClient = null;
        _botAvatarBytes = null;
        _activePin = null;
    }

    private void SetVisualState(SetupVisualState state)
    {
        _currentState = state;

        Title = state == SetupVisualState.Intro
            ? "Follow these steps to connect your device"
            : "Connect MetroSync";

        if (IntroPanel != null)
        {
            IntroPanel.Visibility = state == SetupVisualState.Intro ? Visibility.Visible : Visibility.Collapsed;
        }

        if (WizardPanel != null)
        {
            WizardPanel.Visibility = state != SetupVisualState.Intro ? Visibility.Visible : Visibility.Collapsed;
        }

        State1Panel.Visibility = state == SetupVisualState.TokenEntry ? Visibility.Visible : Visibility.Collapsed;
        State2Panel.Visibility = state == SetupVisualState.PollingWait ? Visibility.Visible : Visibility.Collapsed;
        State4Panel.Visibility = state == SetupVisualState.ManualEntry ? Visibility.Visible : Visibility.Collapsed;

        if (State1Actions != null) State1Actions.Visibility = state == SetupVisualState.TokenEntry ? Visibility.Visible : Visibility.Collapsed;
        if (State2Actions != null) State2Actions.Visibility = state == SetupVisualState.PollingWait ? Visibility.Visible : Visibility.Collapsed;
        if (State4Actions != null) State4Actions.Visibility = state == SetupVisualState.ManualEntry ? Visibility.Visible : Visibility.Collapsed;

        if (PollingProgressRing != null)
        {
            if (state == SetupVisualState.PollingWait)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    PollingProgressRing.IsIndeterminate = false;
                    PollingProgressRing.IsIndeterminate = true;
                }, System.Windows.Threading.DispatcherPriority.Loaded).FireAndForget("MetroSyncSetupDialog.SetIndeterminate");
            }
            else
            {
                PollingProgressRing.IsIndeterminate = false;
            }
        }

        BotTokenInput.IsEnabled = state is SetupVisualState.TokenEntry or SetupVisualState.ManualEntry;
        ManualIdToggleButton.Visibility = state is not (SetupVisualState.ManualEntry or SetupVisualState.Intro) ? Visibility.Visible : Visibility.Collapsed;

        if (state == SetupVisualState.TokenEntry)
        {
            BotTokenInput.Focus();
        }
    }

    private void ShowError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            InlineErrorText.Text = string.Empty;
            InlineErrorText.Visibility = Visibility.Collapsed;
        }
        else
        {
            InlineErrorText.Text = message;
            InlineErrorText.Visibility = Visibility.Visible;
        }
    }

    private void CancelPolling()
    {
        try
        {
            if (PollingProgressRing != null)
            {
                PollingProgressRing.IsIndeterminate = false;
            }
            _pollingCts?.Cancel();
            _pollingCts?.Dispose();
        }
        catch (Exception ex)
        {
            // Ignored on cleanup
            Safe.Ignore(ex, "MetroSyncSetupDialog.CancelPolling");
        }
        finally
        {
            _pollingCts = null;
        }
    }

    private void OnIntroNextClick(object sender, RoutedEventArgs e)
    {
        SetVisualState(SetupVisualState.TokenEntry);
    }

    private void OnInstructionsClick(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        SetVisualState(SetupVisualState.Intro);
    }

    private async void OnContinueClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ProcessTokenContinueAsync();
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.OnContinueClick", _currentBotToken);
        }
    }

    private async void OnBotTokenInputKeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (e.Key == Key.Enter && _currentState == SetupVisualState.TokenEntry)
            {
                e.Handled = true;
                await ProcessTokenContinueAsync();
            }
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.OnBotTokenInputKeyDown", _currentBotToken);
        }
    }

    private void OnBotTokenPasswordChanged(object sender, RoutedEventArgs e)
    {
        _botUser = null;
        _currentBotToken = null;
        _botAvatarBytes = null;
        _activePin = null;
        ShowError(null);
    }

    private async Task ProcessTokenContinueAsync()
    {
        if (_isClosed || !ContinueButton.IsEnabled) return;

        ShowError(null);
        var token = BotTokenInput.Password?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            ShowError("Token not valid.");
            return;
        }

        ContinueButton.IsEnabled = false;
        var ct = _dialogCts.Token;

        try
        {
            _currentBotToken = token;
            _ownedClient?.Dispose();
            _ownedClient = TelegramHttpTransport.CreateDedicatedClient();
            _transport = new TelegramHttpTransport(_ownedClient, new Uri("https://api.telegram.org"), token);

            _botUser = await _transport.GetMeAsync(ct).ConfigureAwait(true);
            if (_isClosed || ct.IsCancellationRequested) return;

            try
            {
                _botAvatarBytes = await _transport.GetBotPhotoBytesAsync(_botUser.Username, _botUser.Id, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed)
            {
                return;
            }
            catch (Exception ex)
            {
                Safe.Ignore(ex, "MetroSyncSetupDialog.GetBotPhoto");
                _botAvatarBytes = null;
            }

            if (_isClosed || ct.IsCancellationRequested) return;

            var botHandle = !string.IsNullOrWhiteSpace(_botUser.Username)
                ? $"@{_botUser.Username}"
                : (!string.IsNullOrWhiteSpace(_botUser.FirstName) ? _botUser.FirstName : "your bot");

            if (PollingBotNameRun != null)
            {
                PollingBotNameRun.Text = botHandle;
            }

            if (OpenTelegramButton != null)
            {
                OpenTelegramButton.Visibility = !string.IsNullOrWhiteSpace(_botUser.Username)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            _activePin = MetroSyncPairingService.GeneratePin();
            PinDigitsList.ItemsSource = _activePin.ToCharArray();
            ResetCopyIcon();

            SetVisualState(SetupVisualState.PollingWait);
            StartPolling(token, _activePin);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || _isClosed)
        {
            Safe.Ignore(ex, "MetroSyncSetupDialog.ProcessTokenCanceled");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 401)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ProcessToken.Unauthorized", token);
            if (!_isClosed) ShowError("Token not valid.");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 409)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ProcessToken.Conflict", token);
            if (!_isClosed) ShowError("Another app or webhook is already using this bot.");
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ProcessToken", token);
            if (!_isClosed) ShowError(MetroSyncWidgetViewModel.RedactBotToken(ex.Message, token));
        }
        finally
        {
            if (!_isClosed)
            {
                ContinueButton.IsEnabled = true;
            }
        }
    }

    private void StartPolling(string token, string pin)
    {
        CancelPolling();
        if (_transport == null) return;

        _pollingCts = new CancellationTokenSource();
        var ct = _pollingCts.Token;

        Task.Run(async () =>
        {
            try
            {
                var result = await _pairingService.WaitForPairingAsync(_transport, token, pin, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || result.Status == PairingStatus.Cancelled)
                {
                    return;
                }

                await Dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested) return;

                    if (result.IsSuccess && result.UserId is long userId)
                    {
                        SaveAndConnect(token, userId);
                    }
                    else
                    {
                        ShowError(MetroSyncWidgetViewModel.RedactBotToken(
                            result.ErrorMessage ?? "Pairing failed.",
                            token));
                        SetVisualState(SetupVisualState.TokenEntry);
                    }
                });
            }
            catch (OperationCanceledException ex)
            {
                Safe.Ignore(ex, "MetroSyncSetupDialog.PollingCanceled");
            }
            catch (Exception ex)
            {
                TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.Polling", token);
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosed) return;
                    ShowError(MetroSyncWidgetViewModel.RedactBotToken(ex.Message, _currentBotToken));
                    SetVisualState(SetupVisualState.TokenEntry);
                });
            }
        }, ct).FireAndForget("MetroSyncSetupDialog.PollingTask");
    }

    private void OnPollingCancelClick(object sender, RoutedEventArgs e)
    {
        CancelPolling();
        _activePin = null;
        ShowError(null);
        SetVisualState(SetupVisualState.TokenEntry);
    }

    private async void OnCopyCodeClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_activePin)) return;

        Safe.Try(() => Clipboard.SetText(_activePin), "MetroSyncSetupDialog.CopyCode");
        CopyCodeIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Checkmark24;
        CopyCodeIcon.SetResourceReference(Control.ForegroundProperty, "StatusSuccessBrush");

        var ct = _pollingCts?.Token ?? CancellationToken.None;
        try
        {
            await Task.Delay(1500, ct).ConfigureAwait(true);
            ResetCopyIcon();
        }
        catch (OperationCanceledException ex)
        {
            Safe.Ignore(ex, "MetroSyncSetupDialog.CopyFeedbackCanceled");
        }
    }

    private void ResetCopyIcon()
    {
        if (CopyCodeIcon == null) return;
        CopyCodeIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Copy24;
        CopyCodeIcon.SetResourceReference(Control.ForegroundProperty, "TextSecondaryBrush");
    }

    private void OnOpenTelegramClick(object sender, RoutedEventArgs e)
    {
        var username = _botUser?.Username;
        if (string.IsNullOrWhiteSpace(username)) return;

        try
        {
            var uri = string.IsNullOrEmpty(_activePin)
                ? new Uri($"https://t.me/{username}")
                : new Uri($"https://t.me/{username}?start={_activePin}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            // Ignore shell launch failures
            Safe.Ignore(ex, "MetroSyncSetupDialog.OpenTelegram");
        }
    }

    private void OnManualIdToggleClick(object sender, RoutedEventArgs e)
    {
        CancelPolling();
        _activePin = null;
        ShowError(null);
        SetVisualState(SetupVisualState.ManualEntry);
        ManualUserIdInput.Focus();
    }

    private void OnManualCancelClick(object sender, RoutedEventArgs e)
    {
        ShowError(null);
        SetVisualState(SetupVisualState.TokenEntry);
    }

    private async void OnManualConnectClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await ProcessManualConnectAsync();
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.OnManualConnectClick", _currentBotToken);
        }
    }

    private async void OnManualUserIdInputKeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await ProcessManualConnectAsync();
            }
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.OnManualUserIdInputKeyDown", _currentBotToken);
        }
    }

    private async Task ProcessManualConnectAsync()
    {
        if (_isClosed || _isSubmittingManual) return;

        ShowError(null);
        var token = BotTokenInput.Password?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            ShowError("Token not valid.");
            return;
        }

        var rawId = ManualUserIdInput.Text?.Trim();
        if (!long.TryParse(rawId, CultureInfo.InvariantCulture, out var userId) || userId <= 0)
        {
            ShowError("User ID not valid.");
            return;
        }

        _isSubmittingManual = true;
        if (ManualConnectButton != null)
        {
            ManualConnectButton.IsEnabled = false;
        }

        var ct = _dialogCts.Token;

        try
        {
            if (_botUser == null || !string.Equals(_currentBotToken, token, StringComparison.Ordinal))
            {
                _currentBotToken = token;
                _ownedClient?.Dispose();
                _ownedClient = TelegramHttpTransport.CreateDedicatedClient();
                _transport = new TelegramHttpTransport(_ownedClient, new Uri("https://api.telegram.org"), token);
                _botUser = await _transport.GetMeAsync(ct).ConfigureAwait(true);
                if (_isClosed || ct.IsCancellationRequested) return;

                try
                {
                    _botAvatarBytes = await _transport.GetBotPhotoBytesAsync(_botUser.Username, _botUser.Id, ct).ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested || _isClosed)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Safe.Ignore(ex, "MetroSyncSetupDialog.ManualBotPhoto");
                    _botAvatarBytes = null;
                }
            }

            if (_isClosed || ct.IsCancellationRequested) return;
            SaveAndConnect(token, userId);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || _isClosed)
        {
            Safe.Ignore(ex, "MetroSyncSetupDialog.ManualConnectCanceled");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 401)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ManualConnect.Unauthorized", token);
            if (!_isClosed) ShowError("Token not valid.");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 409)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ManualConnect.Conflict", token);
            if (!_isClosed) ShowError("Another app or webhook is already using this bot.");
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ManualConnect", token);
            if (!_isClosed) ShowError(MetroSyncWidgetViewModel.RedactBotToken(ex.Message, token));
        }
        finally
        {
            _isSubmittingManual = false;
            if (!_isClosed && ManualConnectButton != null)
            {
                ManualConnectButton.IsEnabled = true;
            }
        }
    }

    internal void SaveAndConnect(string token, long userId)
    {
        try
        {
            var profilePath = _viewModel != null
                ? _viewModel.ProfilePhotoPath
                : Path.Combine(_security.DirectoryPath, "profile.jpg");

            var avatarBytes = _botAvatarBytes;
            if (avatarBytes != null)
            {
                var dir = Path.GetDirectoryName(profilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllBytes(profilePath, avatarBytes);
            }
            else
            {
                if (File.Exists(profilePath))
                {
                    File.Delete(profilePath);
                }
            }
        }
        catch (Exception ex)
        {
            // Profile photo persistence is best-effort
            Safe.Ignore(ex, "MetroSyncSetupDialog.SaveProfilePhoto");
        }

        _security.SaveCredentials(token, userId);
        if (_viewModel != null)
        {
            _viewModel.ConnectAsync(new MetroSyncCredentials(token, userId)).FireAndForget("MetroSyncSetupDialog.ConnectAsync");
        }

        try
        {
            DialogResult = true;
        }
        catch (InvalidOperationException ex)
        {
            // Ignored if window is not displayed modally via ShowDialog
            Safe.Ignore(ex, "MetroSyncSetupDialog.CloseDialogResult");
        }

        Close();
    }
}