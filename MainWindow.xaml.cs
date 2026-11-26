using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AppsLauncher;

/// <summary>一条应用记录，路径相对软件根目录，图标相对数据目录。</summary>
public sealed class AppEntry
{
    public string Path { get; set; } = "";
    public string? Icon { get; set; }
    /// <summary>自定义显示名称，为空时用 exe 文件名。</summary>
    public string? Name { get; set; }
    /// <summary>启动参数，为空表示不带参数。</summary>
    public string? Args { get; set; }
}

/// <summary>启动器自身的设置。</summary>
public sealed class LauncherSettings
{
    public string LauncherName { get; set; } = "应用启动器";
    /// <summary>是否显示顶部菜单栏。</summary>
    public bool ShowToolbar { get; set; } = true;
}

public partial class MainWindow : Window
{
    private const string DataFolderName = "LauncherData";
    private const string LauncherIconName = "launcher.png";
    private const string SettingsFileName = "settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _rootDir;
    private readonly string _dataDir;
    private readonly string _iconsDir;
    private readonly List<AppEntry> _apps = new();

    // 卡片拖动排序状态
    private Point _dragStartPoint;
    private Button? _dragSourceCard;
    private bool _dragStarted;

    public MainWindow()
    {
        InitializeComponent();

        // 启动器所在目录，即软件根目录；配置与图标统一放在 LauncherData
        _rootDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        _dataDir = Path.Combine(_rootDir, DataFolderName);
        _iconsDir = Path.Combine(_dataDir, "icons");
        Directory.CreateDirectory(_iconsDir);

        StatusText.Text = "就绪";
        LoadLauncherIcon();
        LoadSettings();
        UpdateEmptyState();
        LoadConfig();
    }

    private string ConfigPath => Path.Combine(_dataDir, "apps.json");
    private string SettingsPath => Path.Combine(_dataDir, SettingsFileName);

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        ApplyDarkTitleBar(this);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        // 跟随系统强调色（替换资源，DynamicResource 引用会自动刷新）
        if (DwmGetColorizationColor(out uint argb, out _) == 0)
        {
            Color accent = Color.FromRgb(
                (byte)((argb >> 16) & 0xFF),
                (byte)((argb >> 8) & 0xFF),
                (byte)(argb & 0xFF));
            Resources["AccentBrush"] = new SolidColorBrush(accent);
        }
    }

    /// <summary>深色标题栏（Windows 10 1809+ / Windows 11）。</summary>
    private static void ApplyDarkTitleBar(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        int dark = 1;
        if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));
        }
    }

    // ==================== 卡片 ====================

    private Button CreateAppCard(AppEntry app)
    {
        string name = GetDisplayName(app);

        FrameworkElement iconVisual = CreateIconVisual(app.Icon);

        TextBlock nameText = new()
        {
            Text = name,
            Style = (Style)FindResource("CardTitleStyle"),
            Margin = new Thickness(0, 10, 0, 0),
        };

        TextBlock pathText = new()
        {
            Text = app.Path,
            Style = (Style)FindResource("CardPathStyle"),
            ToolTip = ResolveLaunchPath(app.Path),
            Margin = new Thickness(0, 4, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        // 卡片底部：路径状态 + 路径
        DockPanel footer = new() { Margin = new Thickness(0, 4, 0, 0), LastChildFill = true };
        FrameworkElement statusVisual = CreatePathStatus(app);
        DockPanel.SetDock(statusVisual, Dock.Left);
        footer.Children.Add(statusVisual);
        footer.Children.Add(pathText);

        StackPanel content = new();
        content.Children.Add(iconVisual);
        content.Children.Add(nameText);
        content.Children.Add(footer);

        Button card = new()
        {
            Style = (Style)FindResource("AppCardStyle"),
            Content = content,
            Tag = app,
            ToolTip = string.IsNullOrWhiteSpace(app.Args) ? app.Path : $"{app.Path}\n参数：{app.Args}",
        };
        card.Click += AppCard_Click;

        // 拖动排序：按住卡片移动超过阈值即进入拖拽
        card.AllowDrop = true;
        card.PreviewMouseLeftButtonDown += Card_MouseLeftButtonDown;
        card.PreviewMouseMove += Card_MouseMove;
        card.DragOver += Card_DragOver;
        card.Drop += Card_Drop;

        // 右键菜单：运行 / 重新定位 / 参数 / 重命名 / 删除
        ContextMenu menu = new()
        {
            Style = (Style)FindResource("CardContextMenuStyle"),
        };
        menu.Items.Add(CreateMenuItem("以管理员身份运行", (_, _) => LaunchApp(app, asAdmin: true)));
        menu.Items.Add(CreateMenuItem("重新定位", (_, _) => RelocateApp(app)));
        menu.Items.Add(CreateMenuItem("编辑启动参数", (_, _) => EditArguments(app)));
        menu.Items.Add(CreateMenuItem("重命名", (_, _) => RenameApp(app, nameText)));
        menu.Items.Add(CreateMenuItem("删除", (_, _) => DeleteApp(app, card)));
        card.ContextMenu = menu;

        return card;
    }

    /// <summary>路径状态标记：文件存在显示绿色「正常」，否则红色「缺失」。</summary>
    private FrameworkElement CreatePathStatus(AppEntry app)
    {
        bool exists = File.Exists(ResolveLaunchPath(app.Path));
        return new TextBlock
        {
            Text = exists ? "正常" : "缺失",
            FontSize = 11,
            Foreground = (Brush)FindResource(exists ? "OkBrush" : "DangerBrush"),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private MenuItem CreateMenuItem(string header, RoutedEventHandler handler)
    {
        MenuItem item = new()
        {
            Header = header,
            Style = (Style)FindResource("CardMenuItemStyle"),
        };
        item.Click += handler;
        return item;
    }

    // ==================== 拖动排序 ====================

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button card)
        {
            return;
        }

        _dragStartPoint = e.GetPosition(card);
        _dragSourceCard = card;
        _dragStarted = false;
    }

    private void Card_MouseMove(object sender, MouseEventArgs e)
    {
        // _dragStarted 用于拦住拖拽过程中重复触发的移动事件（WPF 在拖拽期间仍持有鼠标捕获）
        if (_dragStarted ||
            e.LeftButton != MouseButtonState.Pressed ||
            _dragSourceCard is null ||
            sender != _dragSourceCard)
        {
            return;
        }

        Button source = _dragSourceCard;
        Point current = e.GetPosition(source);
        if (Math.Abs(current.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _dragStarted = true;
        source.Opacity = 0.45;
        try
        {
            DragDrop.DoDragDrop(
                source,
                new DataObject(typeof(AppEntry), source.Tag),
                DragDropEffects.Move);
        }
        finally
        {
            source.Opacity = 1;
            _dragSourceCard = null;
        }
    }

    private void Card_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(AppEntry)) && sender != _dragSourceCard
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Card_Drop(object sender, DragEventArgs e)
    {
        if (sender is not Button target || target.Tag is not AppEntry targetApp ||
            e.Data.GetData(typeof(AppEntry)) is not AppEntry sourceApp ||
            sourceApp == targetApp)
        {
            return;
        }

        int from = _apps.IndexOf(sourceApp);
        int to = _apps.IndexOf(targetApp);
        if (from < 0 || to < 0)
        {
            return;
        }

        _apps.RemoveAt(from);
        _apps.Insert(to, sourceApp);
        RebuildCards();
        StatusText.Text = "已调整卡片顺序，退出时自动保存";
        e.Handled = true;
    }

    /// <summary>按 _apps 顺序重建卡片。</summary>
    private void RebuildCards()
    {
        AppGrid.Items.Clear();
        foreach (AppEntry app in _apps)
        {
            AppGrid.Items.Add(CreateAppCard(app));
        }

        UpdateEmptyState();
    }

    private void RenameApp(AppEntry app, TextBlock nameText)
    {
        string? newName = PromptText("重命名应用", "输入新的显示名称", GetDisplayName(app));
        if (newName is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(newName))
        {
            StatusText.Text = "名称不能为空";
            return;
        }

        app.Name = newName.Trim();
        nameText.Text = app.Name;
        StatusText.Text = $"已重命名为「{app.Name}」，退出时自动保存";
    }

    private void DeleteApp(AppEntry app, Button card)
    {
        string name = GetDisplayName(app);
        if (!PromptConfirm("删除应用", $"确定要从启动器中移除「{name}」吗？", "删除"))
        {
            return;
        }

        _apps.Remove(app);
        AppGrid.Items.Remove(card);
        DeleteIconIfUnused(app.Icon);
        UpdateEmptyState();
        StatusText.Text = $"已删除「{name}」，退出时自动保存";
    }

    /// <summary>删除不再被其他应用引用的图标文件（仅限数据目录内的 icons）。</summary>
    private void DeleteIconIfUnused(string? iconRelativePath)
    {
        if (string.IsNullOrWhiteSpace(iconRelativePath))
        {
            return;
        }

        if (_apps.Any(a => string.Equals(a.Icon, iconRelativePath, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        string fullPath = Path.Combine(_dataDir, iconRelativePath);
        if (!fullPath.StartsWith(_iconsDir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (Exception)
        {
            // 图标删除失败不影响移除应用
        }
    }

    /// <summary>优先显示提取好的图标文件，没有则回退到默认字形图标。</summary>
    private FrameworkElement CreateIconVisual(string? iconRelativePath)
    {
        string? fullPath = null;
        if (!string.IsNullOrWhiteSpace(iconRelativePath))
        {
            fullPath = Path.Combine(_dataDir, iconRelativePath);
        }

        if (fullPath is not null && File.Exists(fullPath))
        {
            try
            {
                // OnLoad 读取后释放文件句柄，删除应用时才能清理图标文件
                BitmapImage bitmap = new();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(fullPath);
                bitmap.EndInit();
                bitmap.Freeze();

                return new Image
                {
                    Source = bitmap,
                    Width = 40,
                    Height = 40,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
            }
            catch (Exception)
            {
                // 图标文件损坏时回退
            }
        }

        return new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)FindResource("IconBackgroundBrush"),
            Child = new TextBlock
            {
                Text = "\uE71D",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 18,
                Foreground = (Brush)FindResource("TextBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private void AddAppCard(AppEntry app)
    {
        AppGrid.Items.Add(CreateAppCard(app));
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = AppGrid.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string GetAppName(string storedPath)
    {
        string name = Path.GetFileNameWithoutExtension(storedPath);
        return string.IsNullOrWhiteSpace(name) ? "应用" : name;
    }

    /// <summary>卡片显示名称：优先使用自定义名称。</summary>
    private static string GetDisplayName(AppEntry app) =>
        string.IsNullOrWhiteSpace(app.Name) ? GetAppName(app.Path) : app.Name;

    // ==================== 路径 ====================

    /// <summary>根目录下保存相对路径，根目录外保留绝对路径。</summary>
    private string ToStoredPath(string fullPath)
    {
        string relative = Path.GetRelativePath(_rootDir, fullPath);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? fullPath
            : relative;
    }

    private string ResolveLaunchPath(string storedPath) =>
        Path.IsPathRooted(storedPath)
            ? Path.GetFullPath(storedPath)
            : Path.GetFullPath(Path.Combine(_rootDir, storedPath));

    // ==================== 添加 / 启动 ====================

    private void AddAppButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "选择要添加的应用程序（可多选）",
            Filter = "应用程序 (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = true,
            // 默认从启动器所在目录（当前目录）开始浏览
            InitialDirectory = _rootDir,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        // 多选时批量添加，图标统一自动提取
        if (dialog.FileNames.Length > 1)
        {
            int added = 0;
            int skipped = 0;
            foreach (string file in dialog.FileNames)
            {
                string stored = ToStoredPath(file);
                if (_apps.Any(a => string.Equals(a.Path, stored, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped++;
                    continue;
                }

                string appName = GetAppName(stored);
                AppEntry batchEntry = new()
                {
                    Path = stored,
                    Icon = ExtractIconIntoStore(file, appName),
                };
                _apps.Add(batchEntry);
                AddAppCard(batchEntry);
                added++;
            }

            StatusText.Text = skipped > 0
                ? $"已批量添加 {added} 个应用，跳过 {skipped} 个重复项"
                : $"已批量添加 {added} 个应用";
            return;
        }

        string fullPath = dialog.FileName;
        string storedPath = ToStoredPath(fullPath);

        if (_apps.Any(a => string.Equals(a.Path, storedPath, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = "该应用已在列表中";
            return;
        }

        string name = GetAppName(storedPath);

        // 手动选择图标来源
        IconOption option = PromptIconChoice(name);
        string? iconPath = null;
        switch (option)
        {
            case IconOption.Extract:
                iconPath = ExtractIconIntoStore(fullPath, name);
                if (iconPath is null)
                {
                    StatusText.Text = $"{name}：未能提取图标，已使用默认图标";
                }
                break;
            case IconOption.ChooseImage:
                iconPath = ChooseIconIntoStore(name);
                if (iconPath is null)
                {
                    StatusText.Text = $"{name}：未选择图标，已使用默认图标";
                }
                break;
            default:
                break;
        }

        AppEntry entry = new() { Path = storedPath, Icon = iconPath };
        _apps.Add(entry);
        AddAppCard(entry);
        StatusText.Text = $"已添加：{name}";
    }

    private void AppCard_Click(object sender, RoutedEventArgs e)
    {
        // 拖动排序结束时的鼠标抬起不应触发启动
        if (_dragStarted)
        {
            _dragStarted = false;
            return;
        }

        if (sender is not Button { Tag: AppEntry app })
        {
            return;
        }

        LaunchApp(app, asAdmin: false);
    }

    /// <summary>启动应用；文件缺失时提示并可直接重新定位。</summary>
    private void LaunchApp(AppEntry app, bool asAdmin)
    {
        string fullPath = ResolveLaunchPath(app.Path);
        if (!File.Exists(fullPath))
        {
            StatusText.Text = $"找不到应用：{app.Path}";
            if (PromptConfirm(
                    "找不到应用",
                    $"未找到「{GetDisplayName(app)}」：\n{fullPath}\n\n是否重新定位该应用？",
                    "重新定位"))
            {
                RelocateApp(app);
            }

            return;
        }

        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = fullPath,
                WorkingDirectory = Path.GetDirectoryName(fullPath) ?? _rootDir,
                UseShellExecute = true,
                Arguments = app.Args ?? "",
            };
            if (asAdmin)
            {
                startInfo.Verb = "runas";
            }

            Process.Start(startInfo);
            StatusText.Text = asAdmin
                ? $"已以管理员身份启动：{GetDisplayName(app)}"
                : $"已启动：{GetDisplayName(app)}";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 用户在 UAC 授权框中点了取消
            StatusText.Text = "已取消管理员授权";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"启动失败：{ex.Message}";
        }
    }

    /// <summary>为缺失的应用重新选择 exe，保留名称、图标与启动参数。</summary>
    private void RelocateApp(AppEntry app)
    {
        string current = ResolveLaunchPath(app.Path);
        string? initialDir = File.Exists(current) ? Path.GetDirectoryName(current) : null;

        OpenFileDialog dialog = new()
        {
            Title = $"重新定位：{GetDisplayName(app)}",
            Filter = "应用程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true,
            InitialDirectory = initialDir is not null && Directory.Exists(initialDir) ? initialDir : _rootDir,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        string storedPath = ToStoredPath(dialog.FileName);
        if (_apps.Any(a => a != app && string.Equals(a.Path, storedPath, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = "该应用已在列表中";
            return;
        }

        app.Path = storedPath;
        RebuildCards();
        StatusText.Text = $"已重新定位：{GetDisplayName(app)}，退出时自动保存";
    }

    /// <summary>编辑该应用的启动参数，留空即清除。</summary>
    private void EditArguments(AppEntry app)
    {
        string? args = PromptText("编辑启动参数", "输入启动参数（留空表示无）", app.Args ?? "");
        if (args is null)
        {
            return;
        }

        app.Args = string.IsNullOrWhiteSpace(args) ? null : args.Trim();
        StatusText.Text = app.Args is null
            ? $"已清除「{GetDisplayName(app)}」的启动参数，退出时自动保存"
            : $"已设置「{GetDisplayName(app)}」的启动参数，退出时自动保存";
    }

    // ==================== 配置 ====================

    private void SaveConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (SaveAll())
        {
            StatusText.Text = $"已保存配置（{_apps.Count} 个应用）";
        }
    }

    /// <summary>写入应用列表与启动器设置，失败时更新状态栏并返回 false。</summary>
    private bool SaveAll()
    {
        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(_apps, JsonOptions));
            File.WriteAllText(
                SettingsPath,
                JsonSerializer.Serialize(
                    new LauncherSettings
                    {
                        LauncherName = Title,
                        ShowToolbar = ToolbarToggle.IsChecked == true,
                    },
                    JsonOptions));
            return true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"保存失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>关闭窗口前自动保存，避免忘记点「保存配置」。</summary>
    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        SaveAll();
    }

    // ==================== 顶部菜单开关 ====================

    private void ToolbarToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (TopBar is null)
        {
            return;
        }

        TopBar.Visibility = sender is CheckBox { IsChecked: true }
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ==================== 启动器名称 ====================

    private void ChangeLauncherNameButton_Click(object sender, RoutedEventArgs e)
    {
        string? name = PromptText("设置启动器名称", "输入新的启动器名称", Title);
        if (name is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            StatusText.Text = "名称不能为空";
            return;
        }

        ApplyLauncherName(name.Trim());
        StatusText.Text = "已更新启动器名称，退出时自动保存";
    }

    /// <summary>同时更新窗口标题与顶部名称。</summary>
    private void ApplyLauncherName(string name)
    {
        Title = name;
        HeaderTitle.Text = name;
    }

    private void LoadSettings()
    {
        if (!File.Exists(SettingsPath))
        {
            return;
        }

        try
        {
            using FileStream stream = File.OpenRead(SettingsPath);
            LauncherSettings? settings = JsonSerializer.Deserialize<LauncherSettings>(stream, JsonOptions);
            if (settings is not null)
            {
                if (!string.IsNullOrWhiteSpace(settings.LauncherName))
                {
                    ApplyLauncherName(settings.LauncherName.Trim());
                }

                ToolbarToggle.IsChecked = settings.ShowToolbar;
            }
        }
        catch (Exception)
        {
            // 设置文件损坏时使用默认名称
        }
    }

    /// <summary>启动时读取 apps.json，恢复已保存的应用；旧格式或缺少图标的记录会自动提取图标。</summary>
    private void LoadConfig()
    {
        if (!File.Exists(ConfigPath))
        {
            return;
        }

        try
        {
            using FileStream stream = File.OpenRead(ConfigPath);
            using JsonDocument document = JsonDocument.Parse(stream);

            int loaded = 0;
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                AppEntry? entry = ParseEntry(item);
                if (entry is null ||
                    _apps.Any(a => string.Equals(a.Path, entry.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entry.Icon))
                {
                    string fullPath = ResolveLaunchPath(entry.Path);
                    if (File.Exists(fullPath))
                    {
                        entry.Icon = ExtractIconIntoStore(fullPath, GetAppName(entry.Path));
                    }
                }

                _apps.Add(entry);
                AddAppCard(entry);
                loaded++;
            }

            StatusText.Text = $"已加载 {loaded} 个应用";
        }
        catch (Exception)
        {
            StatusText.Text = "配置文件读取失败，可重新添加后保存";
        }
    }

    /// <summary>兼容旧版字符串数组与新对象数组两种格式。</summary>
    private static AppEntry? ParseEntry(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            string? legacyPath = item.GetString();
            return string.IsNullOrWhiteSpace(legacyPath) ? null : new AppEntry { Path = legacyPath };
        }

        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? path = null;
        string? icon = null;
        string? name = null;
        string? args = null;
        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (string.Equals(property.Name, "path", StringComparison.OrdinalIgnoreCase))
            {
                path = property.Value.GetString();
            }
            else if (string.Equals(property.Name, "icon", StringComparison.OrdinalIgnoreCase))
            {
                icon = property.Value.GetString();
            }
            else if (string.Equals(property.Name, "name", StringComparison.OrdinalIgnoreCase))
            {
                name = property.Value.GetString();
            }
            else if (string.Equals(property.Name, "args", StringComparison.OrdinalIgnoreCase))
            {
                args = property.Value.GetString();
            }
        }

        return string.IsNullOrWhiteSpace(path)
            ? null
            : new AppEntry { Path = path, Icon = icon, Name = name, Args = args };
    }

    // ==================== 通用对话框 ====================

    private Window CreateDialogShell(string title, double width, double height)
    {
        Window dialog = new()
        {
            Title = title,
            Owner = this,
            Width = width,
            Height = height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = (Brush)FindResource("WindowBackgroundBrush"),
        };
        dialog.SourceInitialized += (_, _) => ApplyDarkTitleBar(dialog);
        return dialog;
    }

    /// <summary>单行文本输入框；取消返回 null。</summary>
    private string? PromptText(string title, string labelText, string initial)
    {
        Window dialog = CreateDialogShell(title, 420, 205);

        TextBlock label = new()
        {
            Text = labelText,
            FontSize = 13,
            Foreground = (Brush)FindResource("TextBrush"),
        };

        TextBox input = new()
        {
            Text = initial,
            Height = 32,
            Margin = new Thickness(0, 10, 0, 18),
            Background = (Brush)FindResource("SurfaceBrush"),
            Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("BorderBrush"),
            BorderThickness = new Thickness(1),
            CaretBrush = (Brush)FindResource("TextBrush"),
            Padding = new Thickness(8, 0, 8, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        Button okButton = new()
        {
            Style = (Style)FindResource("PrimaryButtonStyle"),
            Content = "确定",
            IsDefault = true,
            Background = (Brush)Resources["AccentBrush"],
        };
        Button cancelButton = new()
        {
            Style = (Style)FindResource("ToolbarButtonStyle"),
            Content = "取消",
            IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0),
        };

        StackPanel buttons = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(okButton);

        StackPanel panel = new() { Margin = new Thickness(20) };
        panel.Children.Add(label);
        panel.Children.Add(input);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        input.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        okButton.Click += (_, _) => dialog.DialogResult = true;
        cancelButton.Click += (_, _) => dialog.DialogResult = false;

        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    /// <summary>确认对话框，返回是否点击了确认。</summary>
    private bool PromptConfirm(string title, string message, string confirmText)
    {
        Window dialog = CreateDialogShell(title, 420, 200);

        TextBlock text = new()
        {
            Text = message,
            FontSize = 13,
            Foreground = (Brush)FindResource("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 18),
        };

        Button confirmButton = new()
        {
            Style = (Style)FindResource("PrimaryButtonStyle"),
            Content = confirmText,
            IsDefault = true,
            Background = (Brush)Resources["AccentBrush"],
        };
        Button cancelButton = new()
        {
            Style = (Style)FindResource("ToolbarButtonStyle"),
            Content = "取消",
            IsCancel = true,
            Margin = new Thickness(8, 0, 0, 0),
        };

        StackPanel buttons = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(confirmButton);

        StackPanel panel = new() { Margin = new Thickness(20) };
        panel.Children.Add(text);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        confirmButton.Click += (_, _) => dialog.DialogResult = true;
        cancelButton.Click += (_, _) => dialog.DialogResult = false;

        return dialog.ShowDialog() == true;
    }

    // ==================== 图标 ====================

    private enum IconOption
    {
        Extract,
        ChooseImage,
        Skip,
    }

    /// <summary>添加应用时手动选择图标来源。</summary>
    private IconOption PromptIconChoice(string appName)
    {
        Window dialog = new()
        {
            Title = "选择图标",
            Owner = this,
            Width = 430,
            Height = 190,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = (Brush)FindResource("WindowBackgroundBrush"),
        };

        TextBlock title = new()
        {
            Text = $"为「{appName}」选择图标",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextBrush"),
        };

        TextBlock hint = new()
        {
            Text = "可以提取 exe 自带图标，也可以从图片文件导入；跳过则使用默认图标。",
            FontSize = 12,
            Foreground = (Brush)FindResource("MutedTextBrush"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 18),
        };

        Button extractButton = new()
        {
            Style = (Style)FindResource("PrimaryButtonStyle"),
            Content = "提取 exe 图标",
            // 弹窗不在主窗口的资源树内，DynamicResource 无法解析，需直接赋强调色
            Background = (Brush)Resources["AccentBrush"],
        };
        Button chooseButton = new()
        {
            Style = (Style)FindResource("ToolbarButtonStyle"),
            Content = "选择图片",
            Margin = new Thickness(8, 0, 0, 0),
        };
        Button skipButton = new()
        {
            Style = (Style)FindResource("ToolbarButtonStyle"),
            Content = "跳过",
            Margin = new Thickness(8, 0, 0, 0),
        };

        StackPanel buttons = new()
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttons.Children.Add(extractButton);
        buttons.Children.Add(chooseButton);
        buttons.Children.Add(skipButton);

        StackPanel panel = new() { Margin = new Thickness(20) };
        panel.Children.Add(title);
        panel.Children.Add(hint);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        IconOption result = IconOption.Skip;
        extractButton.Click += (_, _) => { result = IconOption.Extract; dialog.DialogResult = true; };
        chooseButton.Click += (_, _) => { result = IconOption.ChooseImage; dialog.DialogResult = true; };
        skipButton.Click += (_, _) => { result = IconOption.Skip; dialog.DialogResult = true; };
        dialog.SourceInitialized += (_, _) => ApplyDarkTitleBar(dialog);

        dialog.ShowDialog();
        return result;
    }

    private void ChangeLauncherIconButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new()
        {
            Title = "选择启动器图标",
            Filter = "图标来源 (*.png;*.ico;*.jpg;*.jpeg;*.bmp;*.exe)|*.png;*.ico;*.jpg;*.jpeg;*.bmp;*.exe" +
                     "|图片文件 (*.png;*.ico;*.jpg;*.jpeg;*.bmp)|*.png;*.ico;*.jpg;*.jpeg;*.bmp" +
                     "|程序 (*.exe)|*.exe",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            // 选的是程序时直接提取它自带的大图标
            BitmapSource? bitmap = string.Equals(Path.GetExtension(dialog.FileName), ".exe", StringComparison.OrdinalIgnoreCase)
                ? ExtractBestIcon(dialog.FileName)
                : LoadBitmapFromFile(dialog.FileName);
            if (bitmap is null)
            {
                StatusText.Text = "图标读取失败";
                return;
            }

            string fullPath = Path.Combine(_iconsDir, LauncherIconName);
            SaveBitmapSource(bitmap, fullPath);
            ApplyLauncherIcon(fullPath);

            bool exeIconUpdated = TryUpdateExeIcon(bitmap);
            StatusText.Text = exeIconUpdated
                ? "已更换启动器图标；关闭启动器后 exe 文件图标自动更新"
                : "已更换启动器图标（未能写入 exe 图标）";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"更换图标失败：{ex.Message}";
        }
    }

    // ==================== exe 文件图标 ====================

    /// <summary>把当前启动器 exe 的图标替换为指定图片，成功后返回 true。</summary>
    private bool TryUpdateExeIcon(BitmapSource icon)
    {
        string? exePath = Environment.ProcessPath;
        if (exePath is null ||
            !string.Equals(Path.GetExtension(exePath), ".exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(exePath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string pendingExe = Path.Combine(Path.GetTempPath(), "AppsLauncher_pending.exe");
        try
        {
            // 单文件发布时 PE 之后是 bundle overlay，改资源会把它截断，需要先记下原结构
            long overlayStart = BundlePatcher.GetPeSectionEnd(exePath);
            bool hasOverlay = new FileInfo(exePath).Length > overlayStart;
            if (hasOverlay &&
                !BundlePatcher.TryGetBundleMarker(exePath, overlayStart, out _))
            {
                // 带 overlay 但不是可识别的单文件结构，宁可不写也不要产出坏 exe
                return false;
            }

            // 运行中的 exe 无法直接改写，先复制副本并在副本上替换图标资源
            File.Copy(exePath, pendingExe, true);
            PatchIconResources(pendingExe, icon);

            if (hasOverlay)
            {
                BundlePatcher.MergeOverlay(pendingExe, exePath, overlayStart);
            }

            // 进程退出后由脚本把副本覆盖回原路径并刷新资源管理器图标
            ScheduleFileReplace(pendingExe, exePath);
            return true;
        }
        catch (Exception)
        {
            try
            {
                if (File.Exists(pendingExe))
                {
                    File.Delete(pendingExe);
                }
            }
            catch (Exception)
            {
                // 清理临时文件失败不影响结果
            }

            return false;
        }
    }

    private readonly record struct IconImage(int Size, byte[] Png);

    private static readonly int[] IconSizes = { 16, 32, 48, 64, 128, 256 };

    private const int RtIcon = 3;
    private const int RtGroupIcon = 14;

    private static void PatchIconResources(string exePath, BitmapSource icon)
    {
        List<IconImage> images = BuildIconImages(icon);
        byte[] groupData = BuildGroupIconData(images);

        IntPtr update = BeginUpdateResource(exePath, false);
        if (update == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        bool succeeded = false;
        try
        {
            for (int i = 0; i < images.Count; i++)
            {
                WriteResource(update, RtIcon, i + 1, images[i].Png);
            }

            WriteResource(update, RtGroupIcon, 1, groupData);
            succeeded = true;
        }
        finally
        {
            EndUpdateResource(update, !succeeded);
        }
    }

    private static void WriteResource(IntPtr update, int type, int id, byte[] data)
    {
        IntPtr buffer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, buffer, data.Length);
            if (!UpdateResource(update, (IntPtr)type, (IntPtr)id, 0, buffer, (uint)data.Length))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>按 16/32/48/64/128/256 缩放并编码为 PNG，供 RT_ICON 使用。</summary>
    private static List<IconImage> BuildIconImages(BitmapSource source)
    {
        List<IconImage> result = new();
        foreach (int size in IconSizes)
        {
            double scale = (double)size / source.PixelWidth;
            BitmapSource frame = Math.Abs(scale - 1.0) < 0.01
                ? source
                : new TransformedBitmap(source, new ScaleTransform(scale, scale));

            PngBitmapEncoder encoder = new();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using MemoryStream stream = new();
            encoder.Save(stream);
            result.Add(new IconImage(size, stream.ToArray()));
        }

        return result;
    }

    /// <summary>构造 RT_GROUP_ICON 数据，引用 RT_ICON 1..N。</summary>
    private static byte[] BuildGroupIconData(List<IconImage> images)
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);

        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)images.Count);
        for (int i = 0; i < images.Count; i++)
        {
            byte dimension = (byte)(images[i].Size >= 256 ? 0 : images[i].Size);
            writer.Write(dimension);
            writer.Write(dimension);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write((uint)images[i].Png.Length);
            writer.Write((ushort)(i + 1));
        }

        return stream.ToArray();
    }

    /// <summary>写一个开机等待脚本：等本进程退出后覆盖 exe，并通知资源管理器刷新图标。</summary>
    private static void ScheduleFileReplace(string pendingExe, string targetExe)
    {
        const string template = @"
$target = '@TARGET@'
$source = '@SOURCE@'
$targetPid = @PID@
while (Get-Process -Id $targetPid -ErrorAction SilentlyContinue) { Start-Sleep -Milliseconds 500 }
Start-Sleep -Milliseconds 600
try { Copy-Item -LiteralPath $source -Destination $target -Force } catch { }
Remove-Item -LiteralPath $source -Force -ErrorAction SilentlyContinue
Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class ShellRefresh { [DllImport(""shell32.dll"")] public static extern void SHChangeNotify(int e, uint f, IntPtr a, IntPtr b); public static void Refresh() { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } }'
[ShellRefresh]::Refresh()
Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue
";

        string script = template
            .Replace("@TARGET@", targetExe.Replace("'", "''"))
            .Replace("@SOURCE@", pendingExe.Replace("'", "''"))
            .Replace("@PID@", Environment.ProcessId.ToString());

        string scriptPath = Path.Combine(Path.GetTempPath(), "AppsLauncher_update.ps1");
        File.WriteAllText(scriptPath, script, new UTF8Encoding(true));

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    private void LoadLauncherIcon()
    {
        string path = Path.Combine(_iconsDir, LauncherIconName);
        if (File.Exists(path))
        {
            ApplyLauncherIcon(path);
        }
    }

    private void ApplyLauncherIcon(string fullPath)
    {
        try
        {
            // OnLoad 读取后释放文件句柄，之后才能再次覆盖写入图标文件
            BitmapImage bitmap = new();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(fullPath);
            bitmap.EndInit();
            bitmap.Freeze();
            Icon = bitmap;
        }
        catch (Exception)
        {
            // 图标无效时保持默认图标
        }
    }

    /// <summary>从 exe 提取图标并保存为 PNG，返回相对数据目录的路径。</summary>
    private string? ExtractIconIntoStore(string exePath, string appName)
    {
        try
        {
            BitmapSource? bitmap = ExtractBestIcon(exePath);
            return bitmap is null ? null : SaveIconBitmap(bitmap, appName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string? ChooseIconIntoStore(string appName)
    {
        OpenFileDialog dialog = new()
        {
            Title = "选择图标图片",
            Filter = "图片文件 (*.png;*.ico;*.jpg;*.jpeg;*.bmp)|*.png;*.ico;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return null;
        }

        try
        {
            BitmapSource? bitmap = LoadBitmapFromFile(dialog.FileName);
            return bitmap is null ? null : SaveIconBitmap(bitmap, appName);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string SaveIconBitmap(BitmapSource bitmap, string appName)
    {
        string fileName = SanitizeFileName(appName) + ".png";
        string fullPath = Path.Combine(_iconsDir, fileName);
        SaveBitmapSource(bitmap, fullPath);
        return Path.Combine("icons", fileName);
    }

    private static void SaveBitmapSource(BitmapSource bitmap, string fullPath)
    {
        PngBitmapEncoder encoder = new();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(fullPath);
        encoder.Save(stream);
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(safe) ? "app" : safe;
    }

    /// <summary>读取图片（含 ico）为位图帧。</summary>
    private static BitmapSource? LoadBitmapFromFile(string path)
    {
        try
        {
            BitmapFrame frame = BitmapFrame.Create(new Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>优先取 256px 大图标，失败时回退到系统关联图标。</summary>
    private static BitmapSource? ExtractBestIcon(string exePath)
    {
        const int size = 256;
        IntPtr[] handles = new IntPtr[1];
        uint[] iconIds = new uint[1];

        uint count = PrivateExtractIcons(exePath, 0, size, size, handles, iconIds, 1, 0);
        if (count > 0 && handles[0] != IntPtr.Zero)
        {
            try
            {
                return ToBitmapSource(handles[0]);
            }
            finally
            {
                DestroyIcon(handles[0]);
            }
        }

        SHFILEINFO info = new();
        SHGetFileInfo(exePath, 0, ref info, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), ShgfiIcon | ShgfiLargeIcon);
        if (info.hIcon != IntPtr.Zero)
        {
            try
            {
                return ToBitmapSource(info.hIcon);
            }
            finally
            {
                DestroyIcon(info.hIcon);
            }
        }

        return null;
    }

    private static BitmapSource ToBitmapSource(IntPtr hIcon)
    {
        BitmapSource source = Imaging.CreateBitmapSourceFromHIcon(
            hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    private const uint ShgfiIcon = 0x00000100;
    private const uint ShgfiLargeIcon = 0x00000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string path,
        uint fileAttributes,
        ref SHFILEINFO fileInfo,
        uint fileInfoSize,
        uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetColorizationColor(
        out uint colorizationColor,
        [MarshalAs(UnmanagedType.Bool)] out bool colorizationOpaqueBlend);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(
        string fileName,
        int iconIndex,
        int iconWidth,
        int iconHeight,
        [Out] IntPtr[] iconHandles,
        [Out] uint[] iconIds,
        uint iconCount,
        uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr BeginUpdateResource(
        string fileName,
        [MarshalAs(UnmanagedType.Bool)] bool deleteExistingResources);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateResource(
        IntPtr update,
        IntPtr type,
        IntPtr name,
        ushort language,
        IntPtr data,
        uint dataSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndUpdateResource(
        IntPtr update,
        [MarshalAs(UnmanagedType.Bool)] bool discard);
}
