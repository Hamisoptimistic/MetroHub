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
using System.Windows.Threading;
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
    private DispatcherTimer? _expiryTimer;
    private DateTimeOffset _pinExpiresAt;
    private TelegramBotUser? _botUser;
    private byte[]? _botAvatarBytes;
    private string? _currentBotToken;
    private string? _activePin;
    private SetupVisualState _currentState = SetupVisualState.Intro;
    private bool _isClosed;
    private bool _isBusy;
    private bool _webhookClearedForToken;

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
        _pairingService.AttemptFailed += OnPairingAttemptFailed;

        _expiryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _expiryTimer.Tick += OnExpiryTimerTick;

        DataObject.AddPastingHandler(BotTokenInput, OnBotTokenPasting);

        PollingProgressRing.IsVisibleChanged += (s, e) =>
        {
            if (PollingProgressRing.IsVisible &&
                _currentState == SetupVisualState.PollingWait &&
                _pollingCts != null &&
                !_pollingCts.IsCancellationRequested)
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
        DataObject.RemovePastingHandler(BotTokenInput, OnBotTokenPasting);
        _pairingService.AttemptFailed -= OnPairingAttemptFailed;
        if (_expiryTimer != null)
        {
            _expiryTimer.Stop();
            _expiryTimer.Tick -= OnExpiryTimerTick;
            _expiryTimer = null;
        }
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

        Title = "Connect MetroSync";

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

        if (state != SetupVisualState.PollingWait)
        {
            _expiryTimer?.Stop();
            if (RegenerateCodeButton != null)
            {
                RegenerateCodeButton.Visibility = Visibility.Collapsed;
            }
        }

        if (PollingProgressRing != null)
        {
            if (state == SetupVisualState.PollingWait)
            {
                PollingProgressRing.Visibility = Visibility.Visible;
                Dispatcher.InvokeAsync(() =>
                {
                    if (_isClosed || _currentState != SetupVisualState.PollingWait) return;
                    PollingProgressRing.IsIndeterminate = false;
                    PollingProgressRing.IsIndeterminate = true;
                }, DispatcherPriority.Loaded).FireAndForget("MetroSyncSetupDialog.SetIndeterminate");
            }
            else
            {
                PollingProgressRing.IsIndeterminate = false;
            }
        }

        if (BotTokenSection != null)
        {
            BotTokenSection.Visibility = state == SetupVisualState.PollingWait ? Visibility.Collapsed : Visibility.Visible;
        }

        BotTokenInput.IsEnabled = !_isBusy && state is SetupVisualState.TokenEntry or SetupVisualState.ManualEntry;
        ManualIdToggleButton.Visibility = state is not (SetupVisualState.ManualEntry or SetupVisualState.Intro) ? Visibility.Visible : Visibility.Collapsed;

        if (state == SetupVisualState.TokenEntry && !_isBusy)
        {
            BotTokenInput.Focus();
        }
    }

    private void SetBusy(bool isBusy, string? statusText = null)
    {
        if (_isClosed) return;
        _isBusy = isBusy;

        BotTokenInput.IsEnabled = !isBusy && _currentState is SetupVisualState.TokenEntry or SetupVisualState.ManualEntry;
        if (ManualUserIdInput != null) ManualUserIdInput.IsEnabled = !isBusy;
        if (ContinueButton != null) ContinueButton.IsEnabled = !isBusy;
        if (InstructionsButton != null) InstructionsButton.IsEnabled = !isBusy;
        if (ManualConnectButton != null) ManualConnectButton.IsEnabled = !isBusy;
        if (ManualCancelButton != null) ManualCancelButton.IsEnabled = !isBusy;
        if (ManualIdToggleButton != null) ManualIdToggleButton.IsEnabled = !isBusy;
        if (ClearWebhookButton != null) ClearWebhookButton.IsEnabled = !isBusy;
        if (State2ClearWebhookButton != null) State2ClearWebhookButton.IsEnabled = !isBusy;
        if (RegenerateCodeButton != null) RegenerateCodeButton.IsEnabled = !isBusy;

        if (_currentState == SetupVisualState.PollingWait)
        {
            if (ValidationProgressRing != null) ValidationProgressRing.IsIndeterminate = false;
            if (ValidationStatusPanel != null) ValidationStatusPanel.Visibility = Visibility.Collapsed;

            if (isBusy && PollingProgressRing != null && PollingStatusText != null)
            {
                PollingStatusText.Text = statusText ?? "Working...";
                PollingProgressRing.Visibility = Visibility.Visible;
                PollingProgressRing.IsIndeterminate = false;
                PollingProgressRing.IsIndeterminate = true;
            }
            return;
        }

        if (ValidationStatusPanel != null && ValidationProgressRing != null && ValidationStatusText != null)
        {
            if (isBusy)
            {
                ValidationStatusText.Text = statusText ?? "Validating bot token...";
                ValidationStatusPanel.Visibility = Visibility.Visible;
                ValidationProgressRing.IsIndeterminate = false;
                ValidationProgressRing.IsIndeterminate = true;
            }
            else
            {
                ValidationProgressRing.IsIndeterminate = false;
                ValidationStatusPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ShowError(string? message, bool isConflict = false)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            InlineErrorText.Text = string.Empty;
            InlineErrorText.Visibility = Visibility.Collapsed;
            if (PollingErrorText != null)
            {
                PollingErrorText.Text = string.Empty;
                PollingErrorText.Visibility = Visibility.Collapsed;
            }
            if (ManualUserIdErrorText != null)
            {
                ManualUserIdErrorText.Text = string.Empty;
                ManualUserIdErrorText.Visibility = Visibility.Collapsed;
            }
            if (ClearWebhookButton != null)
            {
                ClearWebhookButton.Visibility = Visibility.Collapsed;
            }
            if (State2ClearWebhookButton != null)
            {
                State2ClearWebhookButton.Visibility = Visibility.Collapsed;
            }
            return;
        }

        if (_currentState == SetupVisualState.PollingWait && PollingErrorText != null)
        {
            InlineErrorText.Text = string.Empty;
            InlineErrorText.Visibility = Visibility.Collapsed;
            PollingErrorText.Text = message;
            PollingErrorText.Visibility = Visibility.Visible;
            if (ClearWebhookButton != null)
            {
                ClearWebhookButton.Visibility = Visibility.Collapsed;
            }
            if (State2ClearWebhookButton != null)
            {
                State2ClearWebhookButton.Visibility = isConflict ? Visibility.Visible : Visibility.Collapsed;
            }
            return;
        }

        if (PollingErrorText != null)
        {
            PollingErrorText.Text = string.Empty;
            PollingErrorText.Visibility = Visibility.Collapsed;
        }
        if (State2ClearWebhookButton != null)
        {
            State2ClearWebhookButton.Visibility = Visibility.Collapsed;
        }

        InlineErrorText.Text = message;
        InlineErrorText.Visibility = Visibility.Visible;
        if (ClearWebhookButton != null)
        {
            ClearWebhookButton.Visibility = isConflict ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowManualUserIdError(string? message)
    {
        if (ManualUserIdErrorText == null) return;
        if (string.IsNullOrWhiteSpace(message))
        {
            ManualUserIdErrorText.Text = string.Empty;
            ManualUserIdErrorText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ManualUserIdErrorText.Text = message;
            ManualUserIdErrorText.Visibility = Visibility.Visible;
        }
    }

    private static string FormatSetupError(Exception ex) => ex switch
    {
        TelegramApiException { ErrorCode: 401 or 404 } => "Bot token not accepted. Check it and try again.",
        TelegramApiException { ErrorCode: 409 } => "Bot is already in use by another app.",
        HttpRequestException or TimeoutException or IOException or System.Net.Sockets.SocketException
            => "Can't reach Telegram. Check your internet connection.",
        _ => "Something went wrong. Try again."
    };

    private void ShowConflictError(string? token)
    {
        var message = _webhookClearedForToken
            ? "Webhook cleared, but another app is still polling this bot. Stop that app or create a new bot."
            : "Another app or webhook is using this bot. Stop other apps, or clear the webhook.";
        ShowError(MetroSyncWidgetViewModel.RedactBotToken(message, token), isConflict: true);
    }

    private void CancelPolling()
    {
        _expiryTimer?.Stop();
        var cts = _pollingCts;
        _pollingCts = null;
        try
        {
            if (PollingProgressRing != null)
            {
                PollingProgressRing.IsIndeterminate = false;
            }
            cts?.Cancel();
        }
        catch (Exception ex)
        {
            // Ignored on cleanup
            Safe.Ignore(ex, "MetroSyncSetupDialog.CancelPolling");
        }
    }

    private void OnIntroNextClick(object sender, RoutedEventArgs e)
    {
        SetVisualState(SetupVisualState.TokenEntry);
    }

    private void OnInstructionsClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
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
            if (e.Key == Key.Enter && _currentState == SetupVisualState.TokenEntry && !_isBusy)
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

    private void OnBotTokenPasting(object sender, DataObjectPastingEventArgs e)
    {
        // Wpf.Ui.Controls.PasswordBox can throw ArgumentOutOfRangeException on multi-character paste;
        // apply clipboard text directly to Password instead.
        if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText) ||
            e.DataObject.GetData(DataFormats.UnicodeText) is not string raw)
        {
            return;
        }

        e.CancelCommand();
        var pasted = raw.Replace("\r", string.Empty, StringComparison.Ordinal)
                        .Replace("\n", string.Empty, StringComparison.Ordinal);
        var current = BotTokenInput.Password ?? string.Empty;
        int start = Math.Clamp(BotTokenInput.SelectionStart, 0, current.Length);
        int length = Math.Clamp(BotTokenInput.SelectionLength, 0, current.Length - start);
        string updated = string.Concat(current.AsSpan(0, start), pasted, current.AsSpan(start + length));
        BotTokenInput.Password = updated;
        BotTokenInput.Select(Math.Min(start + pasted.Length, updated.Length), 0);
    }

    private void OnBotTokenPasswordChanged(object sender, RoutedEventArgs e)
    {
        _botUser = null;
        _currentBotToken = null;
        _botAvatarBytes = null;
        _activePin = null;
        _webhookClearedForToken = false;
        ShowError(null);
    }

    private async Task ValidateBotTokenAsync(string token, CancellationToken ct)
    {
        _currentBotToken = token;
        _botUser = null;
        _botAvatarBytes = null;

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
            throw;
        }
        catch (Exception ex)
        {
            Safe.Ignore(ex, "MetroSyncSetupDialog.GetBotPhoto");
            _botAvatarBytes = null;
        }
    }

    private async Task ProcessTokenContinueAsync()
    {
        if (_isClosed || _isBusy || !ContinueButton.IsEnabled) return;

        ShowError(null);
        var token = BotTokenInput.Password?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            ShowError("Token not valid.");
            return;
        }

        SetBusy(true, "Validating bot token...");
        var ct = _dialogCts.Token;

        try
        {
            await ValidateBotTokenAsync(token, ct).ConfigureAwait(true);
            if (_isClosed || ct.IsCancellationRequested || _botUser == null) return;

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

            SetBusy(false);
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
            if (!_isClosed) ShowError("Bot token not accepted. Check it and try again.");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 409)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ProcessToken.Conflict", token);
            if (!_isClosed) ShowConflictError(token);
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ProcessToken", token);
            if (!_isClosed) ShowError(FormatSetupError(ex));
        }
        finally
        {
            if (!_isClosed)
            {
                SetBusy(false);
            }
        }
    }

    private void StartPolling(string token, string pin)
    {
        CancelPolling();
        if (_transport == null) return;

        if (RegenerateCodeButton != null)
        {
            RegenerateCodeButton.Visibility = Visibility.Collapsed;
        }
        if (OpenTelegramButton != null) OpenTelegramButton.IsEnabled = true;
        if (CopyCodeButton != null) CopyCodeButton.IsEnabled = true;
        if (PollingProgressRing != null)
        {
            PollingProgressRing.Visibility = Visibility.Visible;
            PollingProgressRing.IsIndeterminate = false;
            PollingProgressRing.IsIndeterminate = true;
        }

        _pinExpiresAt = DateTimeOffset.UtcNow + _pairingService.Options.ExpiryTimeout;
        UpdateExpiryCountdownText();
        _expiryTimer?.Start();

        var cts = new CancellationTokenSource();
        _pollingCts = cts;
        var ct = cts.Token;

        Task.Run(async () =>
        {
            try
            {
                var result = await _pairingService.WaitForPairingAsync(_transport, token, pin, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || result.Status == PairingStatus.Cancelled)
                {
                    return;
                }

                await Dispatcher.InvokeAsync(async () =>
                {
                    if (_isClosed || ct.IsCancellationRequested) return;

                    _expiryTimer?.Stop();

                    if (result.IsSuccess && result.UserId is long userId)
                    {
                        if (PollingProgressRing != null)
                        {
                            PollingProgressRing.IsIndeterminate = false;
                        }
                        try
                        {
                            await SaveAndConnectAsync(token, userId).ConfigureAwait(true);
                        }
                        catch (Exception ex)
                        {
                            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.SaveAndConnect", token);
                            if (!_isClosed)
                            {
                                SetVisualState(SetupVisualState.TokenEntry);
                                ShowError(FormatSetupError(ex));
                            }
                        }
                    }
                    else if (result.Status is PairingStatus.Expired or PairingStatus.RateLimited)
                    {
                        if (PollingProgressRing != null)
                        {
                            PollingProgressRing.IsIndeterminate = false;
                            PollingProgressRing.Visibility = Visibility.Collapsed;
                        }
                        if (OpenTelegramButton != null) OpenTelegramButton.IsEnabled = false;
                        if (CopyCodeButton != null) CopyCodeButton.IsEnabled = false;
                        if (PollingStatusText != null)
                        {
                            PollingStatusText.Text = result.Status == PairingStatus.Expired
                                ? "Code expired."
                                : "Too many wrong codes.";
                        }
                        ShowError(result.Status == PairingStatus.Expired
                            ? "Generate a new code or enter your user ID manually."
                            : "Generate a new code to try again.");
                        if (RegenerateCodeButton != null)
                        {
                            RegenerateCodeButton.Visibility = Visibility.Visible;
                        }
                    }
                    else if (result.IsConflict)
                    {
                        if (PollingProgressRing != null)
                        {
                            PollingProgressRing.IsIndeterminate = false;
                            PollingProgressRing.Visibility = Visibility.Collapsed;
                        }
                        if (PollingStatusText != null)
                        {
                            PollingStatusText.Text = "Bot conflict.";
                        }
                        ShowConflictError(token);
                    }
                    else
                    {
                        SetVisualState(SetupVisualState.TokenEntry);
                        ShowError(MetroSyncWidgetViewModel.RedactBotToken(
                            result.ErrorMessage ?? "Pairing failed.",
                            token));
                    }
                }).Task.Unwrap().ConfigureAwait(false);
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
                    _expiryTimer?.Stop();
                    SetVisualState(SetupVisualState.TokenEntry);
                    ShowError(FormatSetupError(ex));
                });
            }
            finally
            {
                cts.Dispose();
            }
        }, CancellationToken.None).FireAndForget("MetroSyncSetupDialog.PollingTask");
    }

    private void OnPairingAttemptFailed(object? sender, PairingAttemptFailedEventArgs e)
    {
        if (_isClosed) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (_isClosed || _currentState != SetupVisualState.PollingWait) return;
            int remaining = Math.Max(0, e.MaxAttempts - e.AttemptNumber);
            if (remaining > 0)
            {
                ShowError(remaining == 1
                    ? "Incorrect code. 1 attempt left."
                    : $"Incorrect code. {remaining} attempts left.");
            }
        }).FireAndForget("MetroSyncSetupDialog.OnPairingAttemptFailed");
    }

    private void OnExpiryTimerTick(object? sender, EventArgs e)
    {
        if (_isClosed || _currentState != SetupVisualState.PollingWait)
        {
            _expiryTimer?.Stop();
            return;
        }

        UpdateExpiryCountdownText();
    }

    private void UpdateExpiryCountdownText()
    {
        if (PollingStatusText == null) return;

        var expiresAt = _pairingService.ExpiresAt is { } svcExpires && svcExpires >= _pinExpiresAt - TimeSpan.FromSeconds(5)
            ? svcExpires
            : _pinExpiresAt;
        var remaining = expiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            PollingStatusText.Text = "Code expired.";
            _expiryTimer?.Stop();
            return;
        }

        var totalMinutes = (int)remaining.TotalMinutes;
        PollingStatusText.Text = $"Waiting for code ({totalMinutes}:{remaining.Seconds:D2})";
    }

    private void OnRegenerateCodeClick(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isBusy) return;
        var token = _currentBotToken ?? BotTokenInput.Password?.Trim();
        if (string.IsNullOrWhiteSpace(token) || _transport == null)
        {
            SetVisualState(SetupVisualState.TokenEntry);
            ShowError("Token not valid.");
            return;
        }

        _activePin = MetroSyncPairingService.GeneratePin();
        PinDigitsList.ItemsSource = _activePin.ToCharArray();
        ResetCopyIcon();
        ShowError(null);
        StartPolling(token, _activePin);
    }

    private async void OnClearWebhookClick(object sender, RoutedEventArgs e)
    {
        if (_isClosed || _isBusy) return;

        var token = _currentBotToken ?? BotTokenInput.Password?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            ShowError("Token not valid.");
            return;
        }

        CancelPolling();
        ShowError(null);
        SetBusy(true, "Clearing webhook...");
        var ct = _dialogCts.Token;

        try
        {
            await MetroSyncPairingService.ClearWebhookAsync(token, ct: ct).ConfigureAwait(true);
            if (_isClosed || ct.IsCancellationRequested) return;

            _webhookClearedForToken = true;
            SetBusy(false);

            if (_currentState == SetupVisualState.PollingWait && _transport != null)
            {
                _activePin ??= MetroSyncPairingService.GeneratePin();
                PinDigitsList.ItemsSource = _activePin.ToCharArray();
                StartPolling(token, _activePin);
            }
            else if (_currentState == SetupVisualState.ManualEntry)
            {
                await ProcessManualConnectAsync().ConfigureAwait(true);
            }
            else
            {
                await ProcessTokenContinueAsync().ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || _isClosed)
        {
            Safe.Ignore(ex, "MetroSyncSetupDialog.ClearWebhookCanceled");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 401)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ClearWebhook.Unauthorized", token);
            if (!_isClosed) ShowError("Bot token not accepted. Check it and try again.");
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ClearWebhook", token);
            if (!_isClosed) ShowError(FormatSetupError(ex), isConflict: true);
        }
        finally
        {
            if (!_isClosed)
            {
                SetBusy(false);
            }
        }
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
        if (_isClosed || string.IsNullOrEmpty(_activePin)) return;

        Safe.Try(() => Clipboard.SetText(_activePin), "MetroSyncSetupDialog.CopyCode");
        CopyCodeIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Checkmark24;
        CopyCodeIcon.SetResourceReference(Control.ForegroundProperty, "StatusSuccessBrush");

        var ct = _dialogCts.Token;
        try
        {
            await Task.Delay(1500, ct).ConfigureAwait(true);
            if (!_isClosed)
            {
                ResetCopyIcon();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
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
        if (_isBusy) return;
        CancelPolling();
        _activePin = null;
        ShowError(null);
        SetVisualState(SetupVisualState.ManualEntry);
        ManualUserIdInput.Focus();
    }

    private void OnManualCancelClick(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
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
            if (e.Key == Key.Enter && !_isBusy)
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

    private void OnManualUserIdTextChanged(object sender, TextChangedEventArgs e)
    {
        ShowManualUserIdError(null);
    }

    private async Task ProcessManualConnectAsync()
    {
        if (_isClosed || _isBusy) return;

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
            ShowManualUserIdError("User ID not valid.");
            return;
        }

        SetBusy(true, "Validating bot token...");
        var ct = _dialogCts.Token;

        try
        {
            if (_botUser == null || !string.Equals(_currentBotToken, token, StringComparison.Ordinal))
            {
                await ValidateBotTokenAsync(token, ct).ConfigureAwait(true);
                if (_isClosed || ct.IsCancellationRequested) return;
            }

            await SaveAndConnectAsync(token, userId).ConfigureAwait(true);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || _isClosed)
        {
            Safe.Ignore(ex, "MetroSyncSetupDialog.ManualConnectCanceled");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 401)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ManualConnect.Unauthorized", token);
            if (!_isClosed) ShowError("Bot token not accepted. Check it and try again.");
        }
        catch (TelegramApiException ex) when (ex.ErrorCode == 409)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ManualConnect.Conflict", token);
            if (!_isClosed) ShowConflictError(token);
        }
        catch (Exception ex)
        {
            TelegramHttpTransport.LogRedacted(ex, "MetroSyncSetupDialog.ManualConnect", token);
            if (!_isClosed) ShowError(FormatSetupError(ex));
        }
        finally
        {
            if (!_isClosed)
            {
                SetBusy(false);
            }
        }
    }

    internal void SaveAndConnect(string token, long userId)
    {
        SaveProfilePhotoAndCredentials(token, userId);

        if (_viewModel != null)
        {
            SaveAndConnectAsync(token, userId).FireAndForget("MetroSyncSetupDialog.ConnectAsync");
            return;
        }

        CloseWithSuccess();
    }

    private async Task SaveAndConnectAsync(string token, long userId)
    {
        SaveProfilePhotoAndCredentials(token, userId);

        if (_viewModel != null)
        {
            SetBusy(true, "Connecting...");
            try
            {
                await _viewModel.ConnectAsync(new MetroSyncCredentials(token, userId)).ConfigureAwait(true);
            }
            finally
            {
                if (!_isClosed)
                {
                    SetBusy(false);
                }
            }
        }

        CloseWithSuccess();
    }

    private void SaveProfilePhotoAndCredentials(string token, long userId)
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
    }

    private void CloseWithSuccess()
    {
        if (_isClosed) return;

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