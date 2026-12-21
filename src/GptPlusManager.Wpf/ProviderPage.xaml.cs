using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GptPlusManager.Core.Codex;
using GptPlusManager.Wpf.Services;

namespace GptPlusManager.Wpf;

/// <summary>
/// 「第三方」页面：模式切换、供应商增删改、密钥设置、配置预览、应用并重启。
/// 从主窗口的页面切换进入，不再是模态弹窗。
/// </summary>
public partial class ProviderPage : UserControl
{
    private readonly IProviderManagerService _service;
    private readonly List<ProviderDefinition> _providers = [];
    private readonly Dictionary<ProviderDefinition, string> _savedIds = [];
    private string? _selectedId;
    private bool _loading;

    /// <summary>
    /// 正在把模型对象写回输入框。此期间输入框的 TextChanged 必须被忽略，
    /// 否则"写回"会被当成"用户编辑"再解析一遍，模型列表会被反复重写。
    /// </summary>
    private bool _syncing;
    private bool _keyRevealed;
    private bool _movingKey;
    private CancellationTokenSource? _healthChecks;

    /// <summary>本次载入时是否自动修复了取 token 命令路径（用于提示用户）。</summary>
    private bool _selfHealed;

    /// <summary>
    /// 上一次从配置读到的实际模式。用来判断用户点单选按钮时是否真的需要切换：
    /// 与当前模式相同的点击只是同步显示，不该弹确认框去重启 Codex。
    /// </summary>
    private CodexRoutingMode? _actualMode;

    /// <summary>正在执行切换，防止连点单选按钮时并发写配置。</summary>
    private bool _applying;

    public ProviderPage(IProviderManagerService service)
    {
        InitializeComponent();
        _service = service;
        IsVisibleChanged += (_, _) => { if (!IsVisible) _healthChecks?.Cancel(); };
        Unloaded += (_, _) => _healthChecks?.Cancel();
        ConfigPathText.Text = "配置文件：" + service.ConfigPath;
    }

    /// <summary>模式或供应商发生变化时触发，宿主窗口据此刷新状态栏。</summary>
    public event EventHandler<string>? StatusChanged;

    /// <summary>切到第三方模式后触发：Codex 已重启，账号页的"当前账号"等缓存需要刷新。</summary>
    public event EventHandler? CodexRestarted;

    /// <summary>
    /// 配置里的实际路由模式变化时触发。
    /// 宿主据此更新工具栏按钮的文案——它在官方模式下该写"切回官方"以外的话，
    /// 写错了用户就不知道该点哪个按钮。
    /// </summary>
    public event EventHandler<CodexRoutingMode>? ModeChanged;

    /// <summary>进入本页时调用。</summary>
    public async Task ActivateAsync()
    {
        await LoadAsync();
        ApiKeyBox.Focus();
        if (IsVisible && ProviderList.SelectedItem is ProviderRow row && _savedIds.ContainsKey(row.Definition))
            await CheckConnectionsAsync([row], useInput: false);
    }

    /// <summary>供宿主在切回本页时读取当前模式（标签上做提示用）。</summary>
    public Task<CodexConfigSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default) =>
        _service.GetStatusAsync(cancellationToken);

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

            // 自愈：程序被移动或改名后，配置里记录的取 token 命令就会指向不存在的位置，
            // Codex 只会报"取不到密钥"这类无指向性的错。这里静默修回当前路径，
            // 用户不需要理解发生了什么。
            string? selfHealed = null;
            try
            {
                selfHealed = await _service.RepairTokenCommandPathAsync();
            }
            catch (Exception)
            {
                // 修复失败不影响页面加载；下面的警告会提示用户手动重新应用。
            }

            var snapshot = await _service.GetStatusAsync();
            _selfHealed = selfHealed is not null;
            _actualMode = snapshot.Mode;
            ModeChanged?.Invoke(this, snapshot.Mode);

            OfficialRadio.IsChecked = snapshot.Mode == CodexRoutingMode.Official;
            ThirdPartyRadio.IsChecked = snapshot.Mode == CodexRoutingMode.ThirdParty;

            var modeName = snapshot.Mode == CodexRoutingMode.ThirdParty ? "第三方模式" : "官方模式";
            var warnings = new List<string>();
            if (snapshot.Mode == CodexRoutingMode.ThirdParty)
            {
                if (!snapshot.CatalogFileExists) warnings.Add("目录文件缺失，Codex 将无法启动");
                if (!snapshot.TokenCommandMatchesCurrentApp)
                {
                    warnings.Add("取密钥的命令路径已失效——Codex 会一直取不到 token。" +
                                 "路径指向的是本程序，移动或改名后就会这样。请点「应用并重启 Codex」重新写入");
                }
            }

            // 旧版危险布局：桌面版重写过 config.toml，把我们的结束标记搬到了文件末尾，
            // 于是用户整份配置看起来都在"可删范围"内。新版本已不会误删，
            // 但仍要提示重新应用一次把文件规整干净。
            if (snapshot.HasLegacyBlockLayout)
            {
                warnings.Add("config.toml 被桌面版重写过，托管标记位置异常。" +
                             "新版已能安全处理，但建议点一次「应用并重启 Codex」把文件规整好");
            }

            ModeSummaryText.Text =
                $"当前：{modeName}　·　模型：{snapshot.Model ?? "(官方默认)"}" +
                (warnings.Count > 0 ? "　⚠ " + string.Join("；", warnings) : string.Empty);

            if (_selfHealed)
            {
                // 自动修好了，但仍要告诉用户发生过什么，否则他会困惑于"为什么刚才不能用"。
                StatusText.Text = "检测到本程序位置已变化，已自动修正取密钥的命令路径。" +
                                  "重启 Codex 后生效。";
            }

            var activeId = await _service.GetActiveProviderIdAsync();
            RefreshProviderList(activeId);
            await UpdateKeySummaryAsync(activeId);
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

    private async Task UpdateKeySummaryAsync(string? activeId)
    {
        if (string.IsNullOrWhiteSpace(activeId))
        {
            KeyStatusSummary.Text = _providers.Count == 0 ? "尚未配置供应商" : "未应用到 Codex";
            return;
        }

        var hasKey = await _service.HasApiKeyAsync(activeId);
        var provider = _providers.FirstOrDefault(p =>
            string.Equals(p.Id, activeId, StringComparison.OrdinalIgnoreCase));
        KeyStatusSummary.Text = provider is null
            ? "未应用到 Codex"
            : $"生效中：{provider.DisplayName}　密钥：{(hasKey ? "已设置" : "缺失")}";
    }

    private void RefreshProviderList(string? selectId = null)
    {
        _healthChecks?.Cancel();
        var items = _providers.Select(p => new ProviderRow(p)).ToList();
        ProviderList.ItemsSource = items;

        var target = selectId ?? _selectedId;
        var match = target is null
            ? items.FirstOrDefault()
            : items.FirstOrDefault(i => string.Equals(i.Id, target, StringComparison.OrdinalIgnoreCase))
              ?? items.FirstOrDefault();

        ProviderList.SelectedItem = match;
        if (match is null)
        {
            ClearDetail();
            ShowDetail(false);
        }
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
        public int Revision { get; private set; }
        public bool UsedDraftKey { get; set; }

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

        /// <summary>
        /// 就地刷新标题，而不是重建整个列表。
        ///
        /// <para>重建会重置选中项并再次触发 SelectionChanged，而那个处理器会把供应商字段
        /// 写回输入框——用户在详情里每敲一个字都会被打断。通知式刷新没有这个回路。</para>
        /// </summary>
        public void Refresh()
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Title)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Subtitle)));
        }
    }

    /// <summary>
    /// 模型行的显示包装。
    ///
    /// <para>直接绑 <see cref="ProviderModel"/> 也行，但徽章要算字符串、开关要双向回写，
    /// 包一层能让 XAML 保持声明式，也避免把界面逻辑塞进 Core 模型。</para>
    /// </summary>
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

        /// <summary>
        /// 上下文窗口徽章。显示的是<b>实际生效值</b>——模型没设时用默认值，
        /// 而不是什么都不显示，否则用户看不出这个模型到底按多少算。
        /// </summary>
        public bool HasWindow => true;

        public string WindowBadge => FormatWindow(EffectiveWindow);

        /// <summary>模型自己设的值；未设时为 null。</summary>
        public int? OwnWindow => Model.ContextWindow;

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

        public bool HasFlags => true;

        /// <summary>
        /// 徽章文案：图片能力与工具协议。
        /// 协议只在非常规值（Code mode）时显示——它是"多数情况会坏"的信号，
        /// 摆在行上比藏进编辑框更容易发现问题。
        /// </summary>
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

        /// <summary>开关双向回写：关掉的模型不参与目录生成。</summary>
        public bool Enabled
        {
            get => Model.Enabled;
            set
            {
                if (Model.Enabled == value) return;
                Model.Enabled = value;
                _owner.OnModelToggled();
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Enabled)));
            }
        }

        public void Refresh()
        {
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Slug)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasWindow)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(WindowBadge)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(HasFlags)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(FlagBadge)));
        }
    }

    /// <summary>模型行增删改后同步到供应商对象并刷新界面。</summary>
    private void OnModelToggled()
    {
        SyncModelsFromRows();
        UpdateModelEmptyHint();
    }

    private void SyncModelsFromRows()
    {
        if (Selected is not { } provider) return;
        provider.Models = [.. ModelList.ItemsSource.Cast<ModelRow>().Select(r => r.Model)];
    }

    private void UpdateModelEmptyHint()
    {
        var empty = ModelList.ItemsSource is null || !ModelList.ItemsSource.Cast<ModelRow>().Any();
        ModelEmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty && Selected is { } provider && provider.Models.Count > 0)
        {
            // 行列表还没渲染完，以数据为准。
            ModelEmptyHint.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderModels(ProviderDefinition provider)
    {
        ModelList.ItemsSource = provider.Models.Select(m => new ModelRow(m, this)).ToList();
        UpdateModelEmptyHint();
    }

    private void ShowDetail(bool visible)
    {
        EmptyStatePanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        DetailScroller.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

        // 没有选中项时"删除"是空操作，禁掉比让人点了没反应好。
        DeleteProviderButton.IsEnabled = visible;
        ProviderIdBox.IsEnabled = visible;
        DisplayNameBox.IsEnabled = visible;
        BaseUrlBox.IsEnabled = visible;
        ApiKeyBox.IsEnabled = visible;
        RevealKeyButton.IsEnabled = visible;
        ApiKeyPlainBox.IsEnabled = visible;
        CommandAuthRadio.IsEnabled = visible;
        PlainTokenAuthRadio.IsEnabled = visible;
        AddModelButton.IsEnabled = visible;
        FetchModelsButton.IsEnabled = visible;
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
        ModelEmptyHint.Visibility = Visibility.Collapsed;
        StatusText.Text = string.Empty;
        CommandAuthRadio.IsChecked = true;
        CustomToolsCheck.IsChecked = false;
        WebSearchCheck.IsChecked = false;
        UpdateCapabilityHint();
    }

    private ProviderDefinition? Selected => (ProviderList.SelectedItem as ProviderRow)?.Definition;

    private async void CheckCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (ProviderList.SelectedItem is ProviderRow row)
            await CheckConnectionsAsync([row], useInput: true);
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
        CheckCurrentButton.IsEnabled = false;
        try { await Task.WhenAll(rows.Select(CheckRowAsync)); }
        finally
        {
            if (_healthChecks == checks)
            {
                _healthChecks = null;
                CheckAllButton.Content = "检测全部";
                CheckCurrentButton.IsEnabled = true;
            }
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
                }
                finally { slots.Release(); }
            }
            catch (OperationCanceledException) when (checks.IsCancellationRequested)
            {
                if (revision == row.Revision && _healthChecks == checks) row.SetHealth("已取消");
            }
            catch (Exception)
            {
                if (revision == row.Revision && _healthChecks == checks) row.SetHealth("检测失败，请检查配置", false);
            }
        }
    }

    private void KeyInput_Changed(object sender, RoutedEventArgs e)
    {
        if (!_syncing && !_movingKey && ProviderList.SelectedItem is ProviderRow row) row.Invalidate();
    }

    // ---------- 列表操作 ----------

    private async void ProviderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        foreach (var previous in e.RemovedItems.OfType<ProviderRow>())
            if (previous.UsedDraftKey) previous.Invalidate();
        // 这里刻意不检查 _loading：LoadAsync 期间也要把详情填上，否则会出现
        // "左侧高亮已选中、右侧一片空白"的状态。防止"程序化写入被当成用户编辑"
        // 是 _syncing 的职责，由下面真正写字段时开启。
        var provider = Selected;
        if (provider is null) return;

        _syncing = true;
        try
        {
            _selectedId = provider.Id;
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

            // 切换时立即清空上一个供应商的输入，不能等异步读取结束后再清空。
            ApiKeyBox.Clear();
            ApiKeyPlainBox.Text = string.Empty;
            SetKeyRevealed(false);
            KeyStatusText.Text = "尚未设置密钥";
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
        catch (Exception)
        {
            if (Selected == provider) KeyStatusText.Text = "读取密钥失败，请检查密钥文件";
        }
    }

    private void AddProvider_Click(object sender, RoutedEventArgs e)
    {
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
        RefreshProviderList(provider.Id);
        StatusText.Text = "已新增。改动会在下次「应用并重启 Codex」时自动保存并生效。";
        ProviderIdBox.Focus();
        ProviderIdBox.SelectAll();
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
            RefreshProviderList();
            await UpdateKeySummaryAsync(await _service.GetActiveProviderIdAsync());
            StatusText.Text = "已删除。";
        }
        catch (Exception ex) { StatusText.Text = "删除失败：" + ex.Message; }
        finally { IsEnabled = true; }
    }

    // ---------- 详情编辑 ----------

    private void Detail_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing) return;
        if (Selected is not { } provider) return;

        // 把编辑同步进模型对象，这样"保存"拿到的就是屏幕上的内容。
        provider.Id = ProviderIdBox.Text.Trim();
        provider.DisplayName = DisplayNameBox.Text.Trim();
        provider.BaseUrl = BaseUrlBox.Text.Trim();
        SyncModelsFromRows();

        // 就地刷新左侧标题——重建列表会把用户的输入顶掉（见 ProviderRow.Refresh 注释）。
        if (ProviderList.SelectedItem is ProviderRow row)
        {
            if (sender == BaseUrlBox || sender == ProviderIdBox) row.Invalidate();
            row.Refresh();
        }
    }

    /// <summary>
    /// 拉取端点自己声明的模型 ID，直接覆盖下方列表。
    ///
    /// <para>模型 ID 的写法由端点定义、各家不同（大小写尤其容易错），手填基本靠猜。
    /// 让端点报一份清单是最省事也最不容易错的做法。</para>
    /// </summary>
    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;

        FetchModelsButton.IsEnabled = false;
        StatusText.Text = "正在查询端点…";
        try
        {
            // 用户可能刚改过 Base URL 还没保存，所以传入当前输入框的值。
            var baseUrl = BaseUrlBox.Text.Trim();
            var key = await _service.ResolveApiKeyAsync(_savedIds.GetValueOrDefault(provider), baseUrl, CurrentKeyInput());

            var result = await _service.FetchModelsAsync(baseUrl, key);
            if (Selected != provider || BaseUrlBox.Text.Trim() != baseUrl) return;
            if (!result.Success)
            {
                StatusText.Text = "获取失败：" + result.Error;
                return;
            }

            // 保留用户已填的显示名与逐模型设置：同名（不区分大小写）就沿用，
            // 只把 ID 换成端点的写法；端点新增的模型则补进来。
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
            StatusText.Text =
                $"已从端点获取 {result.Models.Count} 个模型。注意大小写——端点只认这些写法。";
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
        StatusText.Text = $"已添加模型 {edited.Slug}。改动会在下次「应用并重启 Codex」时自动保存并生效。";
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
        StatusText.Text = "模型已修改。改动会在下次「应用并重启 Codex」时自动保存并生效。";
    }

    private void RemoveModel_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;
        if ((sender as FrameworkElement)?.Tag is not ModelRow row) return;

        provider.Models.Remove(row.Model);
        RenderModels(provider);
        StatusText.Text = $"已移除模型 {row.Slug}。改动会在下次「应用并重启 Codex」时自动保存并生效。";
    }

    /// <summary>
    /// 测试<b>单个模型</b>能否正常使用：连通性 → 模型名 → 带工具的请求。
    ///
    /// <para>按模型测而不是按供应商测，因为同一个端点下不同模型的行为可能不同
    /// （有的支持工具、有的不支持，模型名大小写也可能各有要求）。
    /// 只有逐模型验证过，才知道到底是哪个模型有问题。</para>
    ///
    /// <para>第三步是关键：Codex 每次请求都带工具，而不少协议差异只在带工具时才暴露
    /// （就是之前那个 unsupported_feature 的形态）。</para>
    /// </summary>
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

            // 自检必须照抄这个模型的实际工具形态，否则会替一个能用的配置报故障：
            // 端点接不接受取决于发的是 function 还是 custom、有没有 web_search。
            var report = await _service.TestConnectionAsync(
                baseUrl, key, slug,
                usesResponsesLite: row.Model.Protocol == ToolProtocol.CodeMode,
                protocol: row.Model.Protocol,
                supportsCustomTools: provider.SupportsCustomTools,
                supportsWebSearch: provider.SupportsWebSearch);
            StatusText.Text = report.Success
                ? $"{slug} 自检通过。"
                : $"{slug} 自检未通过，详见弹窗。";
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
    }

    /// <summary>
    /// 端点能力开关。默认都关——见 <see cref="ProviderDefinition.SupportsCustomTools"/>。
    /// 勾错不会静默降级：Codex 会把工具原样发出去，由端点 400 拒绝，
    /// 所以这里给出明确的后果提示。
    /// </summary>
    private void Capability_Changed(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } provider) return;

        if (!_loading && !_syncing)
        {
            provider.SupportsCustomTools = CustomToolsCheck.IsChecked == true;
            provider.SupportsWebSearch = WebSearchCheck.IsChecked == true;
        }

        UpdateCapabilityHint();
    }

    private void UpdateCapabilityHint()
    {
        var parts = new List<string>();
        if (CustomToolsCheck.IsChecked != true)
        {
            parts.Add("不发送自定义工具（apply_patch 会退回标准 function 形式）");
        }
        if (WebSearchCheck.IsChecked != true)
        {
            parts.Add("不发送联网搜索工具，切换时会写入 web_search = \"disabled\"");
        }

        CapabilityHintText.Text = parts.Count == 0
            ? "两项都发。仅在端点确实支持时才这样选，否则请求会被拒绝。"
            : "切换后：" + string.Join("；", parts) + "。";
    }

    private void SetKeyRevealed(bool revealed)
    {
        // 只在切换时搬运输入，隐藏后清空明文框，不保留可撤销的密钥历史。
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
            // 睁眼 = 当前明文可见（点它去隐藏）；闭眼 = 当前隐藏（点它去显示）。
            RevealKeyIcon.Data = (System.Windows.Media.Geometry)FindResource(
                revealed ? "IconEyeOff" : "IconEye");
        }
        RevealKeyButton.ToolTip = revealed ? "隐藏密钥" : "显示密钥";
    }

    private void RevealKey_Click(object sender, RoutedEventArgs e) => SetKeyRevealed(!_keyRevealed);

    /// <summary>
    /// 点击「路由模式」单选按钮。
    ///
    /// <para>这里必须<b>直接执行切换</b>，而不是只改提示文字。这个控件摆在
    /// 「路由模式」标题下，看起来就是模式开关；只点亮它、真正的切换藏在工具栏另一个
    /// 按钮里，用户会以为自己点了却没反应——实测正是如此：截图里"官方模式"已选中，
    /// 当前却仍是第三方，用户的理解是"换不回官方"。</para>
    ///
    /// <para>会弹确认框（切换要重启 Codex，属外部影响操作）；用户取消时把单选按钮
    /// 拨回实际模式，避免留下"显示官方、实际第三方"的错位状态。</para>
    /// </summary>
    private async void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading || _syncing) return;

        var wantsThirdParty = ThirdPartyRadio.IsChecked == true;

        // 与当前实际模式一致（含首次载入后的同步）时不切换，只更新提示。
        if (_actualMode is not { } actual || wantsThirdParty == (actual == CodexRoutingMode.ThirdParty))
        {
            StatusText.Text = wantsThirdParty
                ? "点右上「应用并重启 Codex」进入第三方模式。"
                : "选择官方模式即可切回官方。";
            return;
        }

        await ApplyAsync();

        // 无论成功、失败还是用户取消，都把单选按钮对齐到配置的真实状态。
        await SyncModeRadiosAsync();
    }

    /// <summary>把单选按钮对齐到配置里的真实模式。</summary>
    private async Task SyncModeRadiosAsync()
    {
        CodexRoutingMode mode;
        try
        {
            mode = (await _service.GetStatusAsync()).Mode;
        }
        catch (Exception)
        {
            return; // 读不到状态时保持原样，总比乱拨开关好。
        }

        _actualMode = mode;
        ModeChanged?.Invoke(this, mode);
        _loading = true;
        try
        {
            OfficialRadio.IsChecked = mode == CodexRoutingMode.Official;
            ThirdPartyRadio.IsChecked = mode == CodexRoutingMode.ThirdParty;
        }
        finally
        {
            _loading = false;
        }
    }

    // ---------- 公开动作（由宿主工具栏调用）----------

    private async void SaveProvider_Click(object sender, RoutedEventArgs e)
    {
        if (_applying || _loading || Selected is not { } provider) return;
        IsEnabled = false;
        try
        {
            await SaveCurrentAsync(provider);
            StatusText.Text = "已保存当前供应商和加密密钥。配置变更需应用并重启 Codex。";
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
        ApiKeyBox.Clear();
        ApiKeyPlainBox.Clear();
        SetKeyRevealed(false);
        KeyStatusText.Text = "已加密保存，留空保留原密钥";
        await UpdateKeySummaryAsync(await _service.GetActiveProviderIdAsync());
    }

    private string CurrentKeyInput() => _keyRevealed ? ApiKeyPlainBox.Text : ApiKeyBox.Password;

    public async Task PreviewAsync()
    {
        try
        {
            // 预览也照当前屏幕上的编辑来：先把输入框同步进模型，再按内存里的定义预览。
            // 走磁盘（注册表）会拿到上一次保存的旧定义，和"应用前自动保存"的语义对不上。
            Detail_Changed(this, new RoutedEventArgs());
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
            StatusChanged?.Invoke(this, "已还原到上一次备份。重启 Codex 后生效。");
        }
        catch (Exception exception)
        {
            StatusChanged?.Invoke(this, "还原失败：" + exception.Message);
        }
    }

    /// <summary>按当前选中的单选按钮，应用第三方模式或切回官方模式。</summary>
    public async Task ApplyAsync()
    {
        // 单选按钮现在会直接触发切换，连点两次就会并发写 config.toml。
        // 工具栏按钮有 IsBusy 兜着，但这里也必须自己拦一道。
        if (_applying || _loading || !IsEnabled) return;
        _applying = true;
        IsEnabled = false;
        try
        {
            if (ThirdPartyRadio.IsChecked == true || _actualMode == CodexRoutingMode.Official)
            {
                if (Selected is not { } provider)
                {
                    StatusChanged?.Invoke(this, "请先选择一个供应商。");
                    return;
                }

                Detail_Changed(this, new RoutedEventArgs());
                if (provider.EnabledModels.Count == 0)
                {
                    StatusChanged?.Invoke(this, "请先添加并启用至少一个模型。");
                    return;
                }
                var keyNote = provider.AuthMode == ProviderAuthMode.PlainToken
                    ? "明文模式会将密钥写入 config.toml，后续备份也可能包含密钥。"
                    : "命令式模式通过本地程序读取加密密钥。";

                var searchNote = provider.SupportsWebSearch
                    ? "联网搜索：保留你的设置。"
                    : "联网搜索：该端点不支持，切换后会关掉（切回官方时自动还原你的原设置）。";

                var confirm = MessageBox.Show(
                    $"切换到第三方模式并重启 Codex？\n\n供应商：{provider.DisplayName}\n模型：{provider.Models.Count} 个\n\n" +
                    "官方模型在第三方模式下不显示也不可用。切换前会自动备份 config.toml，登录状态与插件不受影响。\n\n" +
                    keyNote + "\n" + searchNote,
                    "切换模式", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.OK) return;

                await SaveCurrentAsync(provider);
                var result = await _service.ApplyThirdPartyAsync(provider.Id);

                // 保存后再重启：Codex 是启动时读配置的，不重启不生效。
                await _service.RestartCodexAsync();
                CodexRestarted?.Invoke(this, EventArgs.Empty);

                var message =
                    $"已切到第三方模式，Codex 已重启（{result.ModelCount} 个模型，{result.CatalogBytes / 1024} KB）。" +
                    (result.BackupPath is null ? "已创建 config.toml。" : $"备份：{Path.GetFileName(result.BackupPath)}");
                if (!string.IsNullOrEmpty(result.Note)) message += "\n" + result.Note;
                StatusChanged?.Invoke(this, message);
                await LoadAsync();
            }
            else
            {
                var confirm = MessageBox.Show(
                    "切回官方模式并重启 Codex？\n\n未保存的编辑会丢失。历史供应商配置和其中的明文密钥会保留，官方模型列表恢复。",
                    "切换模式", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (confirm != MessageBoxResult.OK) return;

                var backup = await _service.ApplyOfficialAsync();
                await _service.RestartCodexAsync();
                CodexRestarted?.Invoke(this, EventArgs.Empty);
                StatusChanged?.Invoke(this, backup is null
                    ? "此前已是官方模式，未改动配置；Codex 已重启。"
                    : $"已切回官方模式，Codex 已重启。备份：{Path.GetFileName(backup)}");
                await LoadAsync();
            }
        }
        catch (Exception exception)
        {
            StatusChanged?.Invoke(this, "应用失败：" + exception.Message);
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
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
            Padding = new Thickness(12),
        };

        var hint = new TextBlock
        {
            Text = "预览已隐藏供应商密钥。目标文件：" + configPath,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 10, 12, 0),
            FontSize = 11,
            Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"),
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
            Background = (System.Windows.Media.Brush)FindResource("CanvasBrush"),
            Child = panel,
        };
    }
}
