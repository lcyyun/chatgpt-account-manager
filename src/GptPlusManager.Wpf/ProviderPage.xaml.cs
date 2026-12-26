using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GptPlusManager.Core.Codex;
using GptPlusManager.Wpf.Services;

namespace GptPlusManager.Wpf;

/// <summary>供宿主顶栏全局状态条展示的 Codex 路由状态。</summary>
public sealed record CodexRoutingStatus(
    CodexRoutingMode Mode,
    string? ProviderDisplayName,
    string? Model);

/// <summary>
/// 「第三方」页面：供应商列表 + 三层流式详情（基础连接 / 模型列表 / 折叠的高级维护）。
/// </summary>
public partial class ProviderPage : UserControl
{
    private readonly IProviderManagerService _service;
    private readonly List<ProviderDefinition> _providers = [];
    private readonly Dictionary<ProviderDefinition, string> _savedIds = [];
    private string? _selectedId;
    private string? _activeProviderId;
    private bool _loading;
    private bool _syncing;
    private bool _keyRevealed;
    private bool _movingKey;
    private bool _isDirty;
    private bool _idManuallyEdited;
    private bool _isNewDraft;
    private bool _suppressSelectionPrompt;
    private ProviderRow? _pendingSelectionRow;
    private ProviderRow? _previousSelectedRow;
    private CancellationTokenSource? _healthChecks;
    private bool _selfHealed;
    private CodexRoutingMode? _actualMode;
    private bool _applying;

    public ProviderPage(IProviderManagerService service)
    {
        InitializeComponent();
        _service = service;
        IsVisibleChanged += (_, _) => { if (!IsVisible) _healthChecks?.Cancel(); };
        Unloaded += (_, _) => _healthChecks?.Cancel();
        ConfigPathText.Text = "配置文件：" + service.ConfigPath;
    }

    public event EventHandler<string>? StatusChanged;
    public event EventHandler? CodexRestarted;
    public event EventHandler<CodexRoutingMode>? ModeChanged;
    public event EventHandler<CodexRoutingStatus>? RoutingStatusChanged;

    /// <summary>由宿主注入，读取底部「切换后自动重启 Codex」开关状态。</summary>
    public Func<bool>? ShouldAutoRestart { get; set; }

    public async Task ActivateAsync()
    {
        await LoadAsync();
        if (IsVisible && ProviderList.SelectedItem is ProviderRow row && _savedIds.ContainsKey(row.Definition))
            await CheckConnectionsAsync([row], useInput: false);
    }

    public Task<CodexConfigSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        _service.GetStatusAsync(cancellationToken);

    /// <summary>当官方页切回官方模式后，刷新本页生效标记并通知宿主。</summary>
    public async Task RefreshStatusAsync()
    {
        try
        {
            var snapshot = await _service.GetStatusAsync();
            var activeId = await _service.GetActiveProviderIdAsync();
            _actualMode = snapshot.Mode;
            _activeProviderId = snapshot.Mode == CodexRoutingMode.ThirdParty ? activeId : null;
            UpdateRowBadges();
            UpdateHeaderState();
            EmitRoutingStatus(snapshot);
        }
        catch
        {
            // 刷新失败不影响刚完成的切换。
        }
    }

    // ---------- 载入 ----------

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            var saved = await _service.LoadProvidersAsync();
            _providers.Clear();
            _providers.AddRange(saved);
            _savedIds.Clear();
            foreach (var item in saved) _savedIds.Add(item, item.Id);

            string? selfHealed = null;
            try
            {
                selfHealed = await _service.RepairTokenCommandPathAsync();
            }
            catch
            {
                // 修复失败不影响页面加载；下方告警条会提示重新应用。
            }

            var snapshot = await _service.GetStatusAsync();
            _selfHealed = selfHealed is not null;
            _actualMode = snapshot.Mode;
            var activeId = await _service.GetActiveProviderIdAsync();
            _activeProviderId = snapshot.Mode == CodexRoutingMode.ThirdParty ? activeId : null;

            UpdateWarnings(snapshot);
            EmitRoutingStatus(snapshot);

            _isDirty = false;
            _pendingSelectionRow = null;
            DirtyBanner.Visibility = Visibility.Collapsed;

            RefreshProviderList(activeId);
            UpdateHeaderState();
        }
        catch (Exception ex)
        {
            StatusText.Text = "载入供应商失败：" + ex.Message;
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateWarnings(CodexConfigSnapshot snapshot)
    {
        var warnings = new List<string>();
        if (_selfHealed)
        {
            warnings.Add("检测到本程序位置已变化，已自动修正取密钥命令路径；重启 Codex 后生效。");
        }
        if (snapshot.Mode == CodexRoutingMode.ThirdParty)
        {
            if (!snapshot.CatalogFileExists) warnings.Add("模型目录文件缺失，Codex 将无法启动。");
            if (!snapshot.TokenCommandMatchesCurrentApp)
            {
                warnings.Add("取密钥命令路径已失效，请点「重新应用并重启 Codex」修复。");
            }
        }
        if (snapshot.HasLegacyBlockLayout)
        {
            warnings.Add("config.toml 的旧版托管标记位置异常，建议重新应用一次规整文件。");
        }

        if (warnings.Count > 0)
        {
            WarningBannerText.Text = "⚠ " + string.Join(" ", warnings);
            WarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            WarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void EmitRoutingStatus(CodexConfigSnapshot snapshot)
    {
        ModeChanged?.Invoke(this, snapshot.Mode);
        string? activeName = null;
        if (snapshot.Mode == CodexRoutingMode.ThirdParty && !string.IsNullOrWhiteSpace(_activeProviderId))
        {
            var p = _providers.FirstOrDefault(x => string.Equals(x.Id, _activeProviderId, StringComparison.OrdinalIgnoreCase));
            activeName = p is null ? _activeProviderId : (string.IsNullOrWhiteSpace(p.DisplayName) ? p.Id : p.DisplayName);
        }
        RoutingStatusChanged?.Invoke(this, new CodexRoutingStatus(snapshot.Mode, activeName, snapshot.Model));
    }

    private void RefreshProviderList(string? selectId = null)
    {
        _healthChecks?.Cancel();
        var items = _providers.Select(p => new ProviderRow(p)).ToList();
        _suppressSelectionPrompt = true;
        try
        {
            ProviderList.ItemsSource = items;

            var target = selectId ?? _selectedId;
            var match = target is null
                ? items.FirstOrDefault()
                : items.FirstOrDefault(i => string.Equals(i.Id, target, StringComparison.OrdinalIgnoreCase))
                  ?? items.FirstOrDefault();

            ProviderList.SelectedItem = match;
            _previousSelectedRow = match;
            UpdateRowBadges();
            if (match is null)
            {
                ClearDetail();
                ShowDetail(false);
            }
        }
        finally
        {
            _suppressSelectionPrompt = false;
        }
    }

    private void UpdateRowBadges()
    {
        if (ProviderList.ItemsSource is not IEnumerable<ProviderRow> rows) return;
        foreach (var row in rows)
        {
            var isActive = _actualMode == CodexRoutingMode.ThirdParty
                && !string.IsNullOrWhiteSpace(_activeProviderId)
                && string.Equals(row.Id, _activeProviderId, StringComparison.OrdinalIgnoreCase);
            var isSelectedDirty = _isDirty && ReferenceEquals(row, ProviderList.SelectedItem);
            row.SetBadges(isActive, isSelectedDirty);
        }
    }

    private void SetDirty(bool dirty)
    {
        if (_isDirty == dirty && dirty == false)
        {
            UpdateRowBadges();
            UpdateHeaderState();
            return;
        }
        _isDirty = dirty;
        UpdateRowBadges();
        UpdateHeaderState();
    }

    private void UpdateHeaderState()
    {
        var row = ProviderList.SelectedItem as ProviderRow;
        var provider = row?.Definition;
        if (provider is null)
        {
            DetailTitleText.Text = "供应商详情";
            DetailHealthText.Text = string.Empty;
            DetailActiveBadge.Visibility = Visibility.Collapsed;
            SaveProviderButton.Content = "保存";
            SaveProviderButton.ClearValue(BorderBrushProperty);
            EnableProviderLabel.Text = "启用并重启 Codex";
            return;
        }

        var name = string.IsNullOrWhiteSpace(provider.DisplayName) ? provider.Id : provider.DisplayName;
        DetailTitleText.Text = _isDirty ? $"{name} *" : name;
        DetailHealthText.Text = row!.HealthText;

        var isActive = _actualMode == CodexRoutingMode.ThirdParty
            && !string.IsNullOrWhiteSpace(_activeProviderId)
            && string.Equals(provider.Id, _activeProviderId, StringComparison.OrdinalIgnoreCase);
        DetailActiveBadge.Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;

        SaveProviderButton.Content = _isDirty ? "保存 *" : "保存";
        if (_isDirty)
        {
            SaveProviderButton.SetResourceReference(BorderBrushProperty, "AmberBrush");
        }
        else
        {
            SaveProviderButton.ClearValue(BorderBrushProperty);
        }

        EnableProviderLabel.Text = isActive ? "重新应用并重启 Codex" : "启用并重启 Codex";
    }

    private sealed class ProviderRow : System.ComponentModel.INotifyPropertyChanged
    {
        public ProviderRow(ProviderDefinition definition) => Definition = definition;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public ProviderDefinition Definition { get; }
        public string Id => Definition.Id;
        public string Title => string.IsNullOrWhiteSpace(Definition.DisplayName) ? Definition.Id : Definition.DisplayName;
        public string Subtitle => $"{Definition.Id} · {Definition.Models.Count} 个模型";
        public string HealthText { get; private set; } = "尚未检测";
        public bool? Healthy { get; private set; }
        public bool IsActive { get; private set; }
        public bool IsDirty { get; private set; }
        public int Revision { get; private set; }
        public bool UsedDraftKey { get; set; }

        public void SetBadges(bool isActive, bool isDirty)
        {
            if (IsActive != isActive)
            {
                IsActive = isActive;
                PropertyChanged?.Invoke(this, new(nameof(IsActive)));
            }
            if (IsDirty != isDirty)
            {
                IsDirty = isDirty;
                PropertyChanged?.Invoke(this, new(nameof(IsDirty)));
            }
        }

        public void SetHealth(string text, bool? healthy = null)
        {
            HealthText = text;
            Healthy = healthy;
            PropertyChanged?.Invoke(this, new(nameof(HealthText)));
            PropertyChanged?.Invoke(this, new(nameof(Healthy)));
        }

        public void Invalidate()
        {
            Revision++;
            UsedDraftKey = false;
            SetHealth("待重新检测");
        }

        public void Refresh()
        {
            PropertyChanged?.Invoke(this, new(nameof(Title)));
            PropertyChanged?.Invoke(this, new(nameof(Subtitle)));
        }
    }

    private sealed class ModelRow : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly ProviderPage _owner;

        public ModelRow(ProviderModel model, ProviderPage owner)
        {
            Model = model;
            _owner = owner;
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public ProviderModel Model { get; }
        public string Slug => Model.Slug;
        public bool HasWindow => true;
        public string WindowBadge => FormatWindow(EffectiveWindow);
        private int EffectiveWindow => Model.ContextWindow is > 0
            ? Model.ContextWindow!.Value
            : ModelCatalogBuilder.DefaultContextWindow;

        private static string FormatWindow(int tokens) => tokens switch
        {
            >= 1_000_000 when tokens % 1_000_000 == 0 => $"{tokens / 1_000_000}M",
            >= 1_000_000 => $"{tokens / 1_000_000.0:0.#}M",
            >= 1000 => $"{tokens / 1000}K",
            _ => tokens.ToString(),
        };

        public bool HasFlags => !string.IsNullOrEmpty(FlagBadge);

        public string FlagBadge
        {
            get
            {
                var parts = new List<string>();
                if (Model.SupportsImages) parts.Add("vision");
                if (Model.Protocol == ToolProtocol.CodeMode) parts.Add("code mode");
                return string.Join(" · ", parts);
            }
        }

        public bool Enabled
        {
            get => Model.Enabled;
            set
            {
                if (Model.Enabled == value) return;
                Model.Enabled = value;
                _owner.OnModelToggled();
                PropertyChanged?.Invoke(this, new(nameof(Enabled)));
            }
        }

        public void Refresh()
        {
            PropertyChanged?.Invoke(this, new(nameof(Slug)));
            PropertyChanged?.Invoke(this, new(nameof(WindowBadge)));
            PropertyChanged?.Invoke(this, new(nameof(HasFlags)));
            PropertyChanged?.Invoke(this, new(nameof(FlagBadge)));
        }
    }

    private void OnModelToggled()
    {
        SyncModelsFromRows();
        UpdateModelEmptyHint();
        SetDirty(true);
    }

    private void SyncModelsFromRows()
    {
        if (Selected is not { } provider || ModelList.ItemsSource is null) return;
        provider.Models = [.. ModelList.ItemsSource.Cast<ModelRow>().Select(r => r.Model)];
        UpdateModelCount(provider);
    }

    private void UpdateModelCount(ProviderDefinition provider)
    {
        ModelCountText.Text = $"({provider.Models.Count})";
    }

    private void UpdateModelEmptyHint()
    {
        var empty = ModelList.ItemsSource is null || !ModelList.ItemsSource.Cast<ModelRow>().Any();
        ModelEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty && Selected is { } provider && provider.Models.Count > 0)
        {
            ModelEmptyHint.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderModels(ProviderDefinition provider)
    {
        ModelList.ItemsSource = provider.Models.Select(m => new ModelRow(m, this)).ToList();
        UpdateModelCount(provider);
        UpdateModelEmptyHint();
    }

    private void ShowDetail(bool visible)
    {
        EmptyStatePanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        DetailContainer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        DeleteProviderButton.IsEnabled = visible;
        SaveProviderButton.IsEnabled = visible;
        EnableProviderButton.IsEnabled = visible;
    }

    private void ClearDetail()
    {
        ProviderIdBox.Text = string.Empty;
        DisplayNameBox.Text = string.Empty;
        BaseUrlBox.Text = string.Empty;
        ApiKeyBox.Clear();
        ApiKeyPlainBox.Text = string.Empty;
        KeyStatusText.Text = string.Empty;
        ModelList.ItemsSource = null;
        ModelCountText.Text = string.Empty;
        ModelEmptyHint.Visibility = Visibility.Collapsed;
        StatusText.Text = string.Empty;
        CommandAuthRadio.IsChecked = true;
        CustomToolsCheck.IsChecked = false;
        WebSearchCheck.IsChecked = false;
        UpdateCapabilityHint();
    }

    private ProviderDefinition? Selected => (ProviderList.SelectedItem as ProviderRow)?.Definition;

    // ---------- 连接检测 & 合并拉取 ----------

    private async void DetectAndFetch_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is not ProviderRow row) return;
        DetectAndFetchButton.IsEnabled = false;
        try
        {
            await CheckConnectionsAsync([row], useInput: true);
            if (Selected != row.Definition) return;
            if (row.Healthy == true)
            {
                await FetchModelsCoreAsync(row.Definition);
            }
            else
            {
                StatusText.Text = $"连接检测未通过：{row.HealthText}，已跳过拉取模型。";
            }
        }
        finally
        {
            DetectAndFetchButton.IsEnabled = true;
        }
    }

    private async void CheckAll_Click(object sender, RoutedEventArgs e)
    {
        if (_healthChecks is not null) { _healthChecks.Cancel(); return; }
        await CheckConnectionsAsync(ProviderList.Items.Cast<ProviderRow>().ToArray(), useInput: false);
    }

    private async Task CheckConnectionsAsync(ProviderRow[] rows, bool useInput)
    {
        _healthChecks?.Cancel();
        using var checks = new CancellationTokenSource();
        using var slots = new SemaphoreSlim(3);
        _healthChecks = checks;
        CheckAllButton.Content = "取消检测";
        try { await Task.WhenAll(rows.Select(CheckRowAsync)); }
        finally
        {
            if (_healthChecks == checks)
            {
                _healthChecks = null;
                CheckAllButton.Content = "检测全部";
            }
            UpdateHeaderState();
        }

        async Task CheckRowAsync(ProviderRow row)
        {
            var savedId = _savedIds.GetValueOrDefault(row.Definition);
            if (!useInput && (savedId is null || (row.Definition == Selected && !string.IsNullOrWhiteSpace(CurrentKeyInput()))))
            {
                row.SetHealth("有未保存的输入，请单独检测");
                return;
            }
            var revision = row.Revision;
            var url = row.Definition.BaseUrl;
            var input = useInput ? CurrentKeyInput() : string.Empty;
            row.UsedDraftKey = !string.IsNullOrWhiteSpace(input);
            row.SetHealth("检测中…");
            if (ReferenceEquals(row, ProviderList.SelectedItem)) UpdateHeaderState();
            try
            {
                await slots.WaitAsync(checks.Token);
                try
                {
                    if (revision != row.Revision) return;
                    var result = await _service.CheckHealthAsync(savedId, url, input, checks.Token);
                    checks.Token.ThrowIfCancellationRequested();
                    if (revision != row.Revision) return;
                    var latency = result.Milliseconds is long ms ? $" · {ms} ms" : "";
                    var draft = row.UsedDraftKey ? " · 未保存密钥" : "";
                    row.SetHealth($"{result.Status}{latency} · {DateTime.Now:HH:mm}{draft}", result.Healthy);
                    if (ReferenceEquals(row, ProviderList.SelectedItem)) UpdateHeaderState();
                }
                finally { slots.Release(); }
            }
            catch (OperationCanceledException) when (checks.IsCancellationRequested)
            {
                if (revision == row.Revision && _healthChecks == checks) row.SetHealth("已取消");
            }
            catch
            {
                if (revision == row.Revision && _healthChecks == checks) row.SetHealth("检测失败，请检查配置", false);
            }
        }
    }

    private void KeyInput_Changed(object sender, RoutedEventArgs e)
    {
        if (!_syncing && !_movingKey && ProviderList.SelectedItem is ProviderRow row)
        {
            row.Invalidate();
            SetDirty(true);
        }
    }

    // ---------- 列表选择与 Dirty 保护 ----------

    private async void ProviderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionPrompt)
        {
            await LoadSelectedRowAsync(ProviderList.SelectedItem as ProviderRow);
            return;
        }

        var nextRow = ProviderList.SelectedItem as ProviderRow;
        if (!_loading && _isDirty && _previousSelectedRow is not null && nextRow is not null && !ReferenceEquals(_previousSelectedRow, nextRow))
        {
            _pendingSelectionRow = nextRow;
            var prevName = _previousSelectedRow.Title;
            DirtyBannerText.Text = $"「{prevName}」有未保存修改，切换到「{nextRow.Title}」将丢失未保存的更改。";
            DirtyBanner.Visibility = Visibility.Visible;

            _suppressSelectionPrompt = true;
            try
            {
                ProviderList.SelectedItem = _previousSelectedRow;
            }
            finally
            {
                _suppressSelectionPrompt = false;
            }
            return;
        }

        foreach (var previous in e.RemovedItems.OfType<ProviderRow>())
            if (previous.UsedDraftKey) previous.Invalidate();

        _previousSelectedRow = nextRow;
        DirtyBanner.Visibility = Visibility.Collapsed;
        _pendingSelectionRow = null;
        await LoadSelectedRowAsync(nextRow);
    }

    private async Task LoadSelectedRowAsync(ProviderRow? row)
    {
        var provider = row?.Definition;
        if (provider is null) return;

        _syncing = true;
        try
        {
            _selectedId = provider.Id;
            _isNewDraft = !_savedIds.ContainsKey(provider);
            _idManuallyEdited = !_isNewDraft;
            ShowDetail(true);
            ProviderIdBox.Text = provider.Id;
            DisplayNameBox.Text = provider.DisplayName;
            BaseUrlBox.Text = provider.BaseUrl;
            CommandAuthRadio.IsChecked = provider.AuthMode == ProviderAuthMode.Command;
            PlainTokenAuthRadio.IsChecked = provider.AuthMode == ProviderAuthMode.PlainToken;
            CustomToolsCheck.IsChecked = provider.SupportsCustomTools;
            WebSearchCheck.IsChecked = provider.SupportsWebSearch;
            UpdateCapabilityHint();
            RenderModels(provider);

            ApiKeyBox.Clear();
            ApiKeyPlainBox.Text = string.Empty;
            SetKeyRevealed(false);
            KeyStatusText.Text = "尚未设置密钥";
            UpdateHeaderState();
        }
        finally
        {
            _syncing = false;
        }

        if (!_savedIds.TryGetValue(provider, out var savedId)) return;
        try
        {
            var hasKey = await _service.HasApiKeyAsync(savedId);
            if (Selected == provider && hasKey) KeyStatusText.Text = "已加密保存，留空保留原密钥";
        }
        catch
        {
            if (Selected == provider) KeyStatusText.Text = "读取密钥失败，请检查密钥文件";
        }
    }

    private async void DirtyDiscard_Click(object sender, RoutedEventArgs e)
    {
        var target = _pendingSelectionRow;
        DirtyBanner.Visibility = Visibility.Collapsed;
        _pendingSelectionRow = null;
        _isDirty = false;
        try
        {
            var saved = await _service.LoadProvidersAsync();
            _providers.Clear();
            _providers.AddRange(saved);
            _savedIds.Clear();
            foreach (var item in saved) _savedIds.Add(item, item.Id);
            RefreshProviderList(target?.Id);
        }
        catch (Exception ex)
        {
            StatusText.Text = "重载失败：" + ex.Message;
        }
    }

    private async void DirtySave_Click(object sender, RoutedEventArgs e)
    {
        var target = _pendingSelectionRow;
        if (Selected is null) return;
        try
        {
            await SaveCurrentAsync(Selected);
            DirtyBanner.Visibility = Visibility.Collapsed;
            _pendingSelectionRow = null;
            if (target is not null && ProviderList.ItemsSource is IEnumerable<ProviderRow> rows)
            {
                var match = rows.FirstOrDefault(r => string.Equals(r.Id, target.Id, StringComparison.OrdinalIgnoreCase));
                if (match is not null) ProviderList.SelectedItem = match;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    // ---------- 供应商增删改 ----------

    private void AddProvider_Click(object sender, RoutedEventArgs e)
    {
        if (_isDirty && _previousSelectedRow is not null)
        {
            StatusText.Text = "请先保存或放弃当前供应商的未保存修改后再新增。";
            DirtyBannerText.Text = $"「{_previousSelectedRow.Title}」有未保存修改，请先处理。";
            DirtyBanner.Visibility = Visibility.Visible;
            return;
        }

        var index = 1;
        string id;
        do
        {
            id = $"provider{index++}";
        }
        while (_providers.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)));

        var provider = new ProviderDefinition
        {
            Id = id,
            DisplayName = "新供应商",
            BaseUrl = "https://api.example.com/v1",
            AuthMode = ProviderAuthMode.Command,
        };
        _providers.Add(provider);
        _isDirty = true;
        RefreshProviderList(provider.Id);
        StatusText.Text = "已新增供应商。填写显示名将自动生成 ID，填完 Base URL 与密钥后可点「检测连接并拉取模型」。";
        DisplayNameBox.Focus();
        DisplayNameBox.SelectAll();
    }

    private async void DeleteProvider_Click(object sender, RoutedEventArgs e)
    {
        var provider = Selected;
        if (provider is null) return;

        var confirm = MessageBox.Show(
            $"确定删除供应商「{provider.DisplayName}」及其密钥吗？\n\n" +
            "将删除本地加密密钥。已有 config.toml 和备份中的明文不会自动清除。",
            "删除供应商", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;

        IsEnabled = false;
        try
        {
            if (_savedIds.TryGetValue(provider, out var savedId)) await _service.DeleteProviderAsync(savedId);
            _savedIds.Remove(provider);
            _providers.Remove(provider);
            _selectedId = null;
            _isDirty = false;
            DirtyBanner.Visibility = Visibility.Collapsed;
            var snapshot = await _service.GetStatusAsync();
            var activeId = await _service.GetActiveProviderIdAsync();
            _actualMode = snapshot.Mode;
            _activeProviderId = snapshot.Mode == CodexRoutingMode.ThirdParty ? activeId : null;
            RefreshProviderList(activeId);
            EmitRoutingStatus(snapshot);
            StatusText.Text = "已删除。";
        }
        catch (Exception ex) { StatusText.Text = "删除失败：" + ex.Message; }
        finally { IsEnabled = true; }
    }

    private void Detail_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing) return;
        if (Selected is not { } provider) return;

        if (sender == ProviderIdBox)
        {
            _idManuallyEdited = true;
        }
        else if (sender == DisplayNameBox && _isNewDraft && !_idManuallyEdited)
        {
            var suggested = SlugifyId(DisplayNameBox.Text);
            if (!string.IsNullOrEmpty(suggested))
            {
                _syncing = true;
                try { ProviderIdBox.Text = suggested; }
                finally { _syncing = false; }
            }
        }

        provider.Id = ProviderIdBox.Text.Trim();
        provider.DisplayName = DisplayNameBox.Text.Trim();
        provider.BaseUrl = BaseUrlBox.Text.Trim();
        SyncModelsFromRows();

        if (ProviderList.SelectedItem is ProviderRow row)
        {
            if (sender == BaseUrlBox || sender == ProviderIdBox) row.Invalidate();
            row.Refresh();
        }
        SetDirty(true);
    }

    private static string SlugifyId(string displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return string.Empty;
        var ascii = Regex.Replace(displayName.Trim().ToLowerInvariant(), @"[^a-z0-9\-_]+", "-").Trim('-', '_');
        return ascii;
    }

    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;
        await FetchModelsCoreAsync(provider);
    }

    private async Task FetchModelsCoreAsync(ProviderDefinition provider)
    {
        FetchModelsButton.IsEnabled = false;
        StatusText.Text = "正在从端点拉取模型清单…";
        try
        {
            var baseUrl = BaseUrlBox.Text.Trim();
            var key = await _service.ResolveApiKeyAsync(_savedIds.GetValueOrDefault(provider), baseUrl, CurrentKeyInput());

            var result = await _service.FetchModelsAsync(baseUrl, key);
            if (Selected != provider || BaseUrlBox.Text.Trim() != baseUrl) return;
            if (!result.Success)
            {
                StatusText.Text = "获取失败：" + result.Error;
                return;
            }

            var existing = provider.Models.ToList();
            var merged = new List<ProviderModel>();

            foreach (var slug in result.Models)
            {
                var match = existing.FirstOrDefault(m =>
                    string.Equals(m.Slug, slug, StringComparison.OrdinalIgnoreCase));

                if (match is null)
                {
                    merged.Add(new ProviderModel
                    {
                        Slug = slug,
                        DisplayName = $"[第三方] {slug}",
                        ContextWindow = null,
                        SupportsImages = provider.SupportsImages,
                        Enabled = true,
                    });
                }
                else
                {
                    match.Slug = slug;
                    if (string.IsNullOrWhiteSpace(match.DisplayName)) match.DisplayName = $"[第三方] {slug}";
                    merged.Add(match);
                }
            }

            provider.Models = merged;
            RenderModels(provider);
            SetDirty(true);
            StatusText.Text = $"已从端点获取 {result.Models.Count} 个模型。";
        }
        catch (Exception exception)
        {
            StatusText.Text = "获取失败：" + exception.Message;
        }
        finally
        {
            FetchModelsButton.IsEnabled = true;
        }
    }

    // ---------- 模型行操作 ----------

    private void AddModel_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;

        var model = new ProviderModel
        {
            ContextWindow = null,
            SupportsImages = provider.SupportsImages,
            Enabled = true,
        };

        var edited = ModelEditorWindow.ShowDialog(Window.GetWindow(this), model, isNew: true);
        if (edited is null || edited.Slug.Length == 0) return;

        provider.Models.Add(edited);
        RenderModels(provider);
        SetDirty(true);
        StatusText.Text = $"已添加模型 {edited.Slug}。";
    }

    private void EditModel_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;
        if ((sender as FrameworkElement)?.Tag is not ModelRow row) return;

        var edited = ModelEditorWindow.ShowDialog(Window.GetWindow(this), row.Model, isNew: false);
        if (edited is null || edited.Slug.Length == 0) return;

        row.Model.Slug = edited.Slug;
        row.Model.DisplayName = edited.DisplayName;
        row.Model.ContextWindow = edited.ContextWindow;
        row.Model.SupportsImages = edited.SupportsImages;
        row.Model.Protocol = edited.Protocol;
        row.Refresh();
        SyncModelsFromRows();
        SetDirty(true);
        StatusText.Text = "模型已修改。";
    }

    private void RemoveModel_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;
        if ((sender as FrameworkElement)?.Tag is not ModelRow row) return;

        provider.Models.Remove(row.Model);
        RenderModels(provider);
        SetDirty(true);
        StatusText.Text = $"已移除模型 {row.Slug}。";
    }

    private async void TestModel_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;
        if ((sender as FrameworkElement)?.Tag is not ModelRow row) return;

        var slug = row.Model.Slug;
        if (string.IsNullOrWhiteSpace(slug))
        {
            StatusText.Text = "这个模型还没有 ID，无法测试。";
            return;
        }

        if (sender is Button button) button.IsEnabled = false;
        StatusText.Text = $"正在测试 {slug}…";
        try
        {
            var baseUrl = BaseUrlBox.Text.Trim();
            var key = await _service.ResolveApiKeyAsync(_savedIds.GetValueOrDefault(provider), baseUrl, CurrentKeyInput());

            if (string.IsNullOrEmpty(key))
            {
                StatusText.Text = "请先填写 API Key 再测试。";
                return;
            }

            var report = await _service.TestConnectionAsync(
                baseUrl, key, slug,
                usesResponsesLite: row.Model.Protocol == ToolProtocol.CodeMode,
                protocol: row.Model.Protocol,
                supportsCustomTools: provider.SupportsCustomTools,
                supportsWebSearch: provider.SupportsWebSearch);
            StatusText.Text = report.Success ? $"{slug} 自检通过。" : $"{slug} 自检未通过，详见弹窗。";
            ConnectionTestWindow.Show(Window.GetWindow(this), slug, report);
        }
        catch (Exception exception)
        {
            StatusText.Text = "测试失败：" + exception.Message;
        }
        finally
        {
            if (sender is Button b) b.IsEnabled = true;
        }
    }

    private void AuthMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing || Selected is not { } provider) return;
        provider.AuthMode = PlainTokenAuthRadio.IsChecked == true
            ? ProviderAuthMode.PlainToken
            : ProviderAuthMode.Command;
        SetDirty(true);
    }

    private void Capability_Changed(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;
        if (!_loading && !_syncing)
        {
            provider.SupportsCustomTools = CustomToolsCheck.IsChecked == true;
            provider.SupportsWebSearch = WebSearchCheck.IsChecked == true;
            SetDirty(true);
        }
        UpdateCapabilityHint();
    }

    private void UpdateCapabilityHint()
    {
        var parts = new List<string>();
        if (CustomToolsCheck.IsChecked != true)
            parts.Add("不发送自定义工具");
        if (WebSearchCheck.IsChecked != true)
            parts.Add("写入 web_search = \"disabled\"");
        CapabilityHintText.Text = parts.Count == 0
            ? "两项都发，仅在端点确实支持时勾选。"
            : "切换后：" + string.Join("；", parts) + "。";
    }

    private void SetKeyRevealed(bool revealed)
    {
        var value = RevealToggle.Resolve(_keyRevealed, ApiKeyBox.Password, ApiKeyPlainBox.Text);
        _movingKey = true;
        try
        {
            ApiKeyBox.Password = revealed ? string.Empty : value;
            ApiKeyPlainBox.Text = revealed ? value : string.Empty;
        }
        finally { _movingKey = false; }
        _keyRevealed = revealed;
        ApiKeyBox.Visibility = revealed ? Visibility.Collapsed : Visibility.Visible;
        ApiKeyPlainBox.Visibility = revealed ? Visibility.Visible : Visibility.Collapsed;

        if (RevealKeyIcon is not null)
        {
            RevealKeyIcon.Data = (Geometry)FindResource(revealed ? "IconEyeOff" : "IconEye");
        }
        RevealKeyButton.ToolTip = revealed ? "隐藏密钥" : "显示密钥";
    }

    private void RevealKey_Click(object sender, RoutedEventArgs e) => SetKeyRevealed(!_keyRevealed);

    // ---------- 保存 / 预览 / 备份 / 启用 ----------

    private async void SaveProvider_Click(object sender, RoutedEventArgs e)
    {
        if (_applying || _loading || Selected is not { } provider) return;
        IsEnabled = false;
        try
        {
            await SaveCurrentAsync(provider);
            StatusText.Text = "已保存供应商与加密密钥。";
            StatusChanged?.Invoke(this, $"已保存供应商「{provider.DisplayName}」");
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.Message;
        }
        finally { IsEnabled = true; }
    }

    private async Task SaveCurrentAsync(ProviderDefinition provider)
    {
        Detail_Changed(this, new RoutedEventArgs());
        if (_providers.Any(p => p != provider && string.Equals(p.Id, provider.Id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("供应商 ID 重复，请更换 ID。");

        await _service.SaveProviderAsync(provider, _savedIds.GetValueOrDefault(provider), CurrentKeyInput());
        _savedIds[provider] = provider.Id;
        _selectedId = provider.Id;
        _isNewDraft = false;
        ApiKeyBox.Clear();
        ApiKeyPlainBox.Clear();
        SetKeyRevealed(false);
        KeyStatusText.Text = "已加密保存，留空保留原密钥";
        SetDirty(false);
    }

    private string CurrentKeyInput() => _keyRevealed ? ApiKeyPlainBox.Text : ApiKeyBox.Password;

    private async void PreviewConfig_Click(object sender, RoutedEventArgs e) => await PreviewAsync();
    private async void RestoreBackup_Click(object sender, RoutedEventArgs e) => await RestoreLatestBackupAsync();
    private async void EnableProvider_Click(object sender, RoutedEventArgs e) => await ApplyAsync();

    public async Task PreviewAsync()
    {
        try
        {
            if (Selected is not null)
            {
                Selected.Id = ProviderIdBox.Text.Trim();
                Selected.DisplayName = DisplayNameBox.Text.Trim();
                Selected.BaseUrl = BaseUrlBox.Text.Trim();
                SyncModelsFromRows();
            }
            foreach (var provider in _providers) provider.Normalize();
            var preview = await _service.PreviewAsync(Selected);
            var window = new PreviewWindow(preview, _service.ConfigPath, Window.GetWindow(this));
            window.ShowDialog();
        }
        catch (Exception exception)
        {
            StatusText.Text = "预览失败：" + exception.Message;
        }
    }

    public async Task RestoreLatestBackupAsync()
    {
        var latest = _service.FindLatestBackup();
        if (latest is null)
        {
            StatusChanged?.Invoke(this, "没有找到可还原的备份。");
            return;
        }

        var confirm = MessageBox.Show(
            $"用备份覆盖当前 config.toml？\n\n备份：{Path.GetFileName(latest)}\n时间：{File.GetLastWriteTime(latest):yyyy-MM-dd HH:mm:ss}",
            "还原配置", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK) return;

        try
        {
            await _service.RestoreAsync(latest);
            await LoadAsync();
            StatusChanged?.Invoke(this, "已还原到最近一次备份。重启 Codex 后生效。");
        }
        catch (Exception exception)
        {
            StatusChanged?.Invoke(this, "还原失败：" + exception.Message);
        }
    }

    /// <summary>保存当前选中的供应商并写入 config.toml，按宿主自动重启开关重启 Codex。</summary>
    public async Task ApplyAsync()
    {
        if (_applying || _loading || !IsEnabled) return;
        if (Selected is not { } provider)
        {
            StatusChanged?.Invoke(this, "请先选择一个供应商。");
            return;
        }

        _applying = true;
        IsEnabled = false;
        try
        {
            provider.Id = ProviderIdBox.Text.Trim();
            provider.DisplayName = DisplayNameBox.Text.Trim();
            provider.BaseUrl = BaseUrlBox.Text.Trim();
            SyncModelsFromRows();

            if (provider.EnabledModels.Count == 0)
            {
                StatusText.Text = "请先添加并启用至少一个模型。";
                StatusChanged?.Invoke(this, "请先添加并启用至少一个模型。");
                return;
            }

            await SaveCurrentAsync(provider);
            var result = await _service.ApplyThirdPartyAsync(provider.Id);

            var shouldRestart = ShouldAutoRestart?.Invoke() ?? true;
            if (shouldRestart)
            {
                await _service.RestartCodexAsync();
                CodexRestarted?.Invoke(this, EventArgs.Empty);
            }

            var backupNote = result.BackupPath is null ? "已创建 config.toml" : $"备份：{Path.GetFileName(result.BackupPath)}";
            var restartNote = shouldRestart ? "Codex 已重启" : "未自动重启 Codex";
            var message = $"已启用第三方「{provider.DisplayName}」，{restartNote}（{result.ModelCount} 个模型，{backupNote}）。";
            if (!string.IsNullOrEmpty(result.Note)) message += " " + result.Note;

            StatusText.Text = message;
            StatusChanged?.Invoke(this, message);
            await LoadAsync();
        }
        catch (Exception exception)
        {
            StatusText.Text = "启用失败：" + exception.Message;
            StatusChanged?.Invoke(this, "启用失败：" + exception.Message);
        }
        finally
        {
            IsEnabled = true;
            _applying = false;
        }
    }
}

/// <summary>只读预览窗：展示即将写入 config.toml 的内容。</summary>
public partial class PreviewWindow : Window
{
    public PreviewWindow(string content, string configPath, Window? owner)
    {
        Title = "配置预览";
        if (Application.Current?.TryFindResource("AppWindowStyle") is Style windowStyle) Style = windowStyle;
        Width = 760;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = owner;
        ShowInTaskbar = false;

        var box = new TextBox
        {
            Text = content,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (Brush)FindResource("TextBrush"),
            Padding = new Thickness(12),
        };

        var hint = new TextBlock
        {
            Text = "预览已隐藏供应商密钥。目标文件：" + configPath,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 10, 12, 0),
            FontSize = 11,
            Foreground = (Brush)FindResource("MutedBrush"),
        };

        var close = new Button
        {
            Content = "关闭",
            Width = 88,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Right,
            Style = (Style)FindResource("ModernButton"),
            IsCancel = true,
        };

        var panel = new DockPanel();
        DockPanel.SetDock(hint, Dock.Top);
        DockPanel.SetDock(close, Dock.Bottom);
        panel.Children.Add(hint);
        panel.Children.Add(close);
        panel.Children.Add(box);

        Content = new Border
        {
            Padding = new Thickness(10),
            Background = (Brush)FindResource("CanvasBrush"),
            Child = panel,
        };
    }
}
