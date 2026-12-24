using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VzAiStudio.App.ViewModels;

namespace VzAiStudio.App.Views;

/// <summary>
/// 歡迎首頁：沒有開啟工程時（或從工作區按「首頁」時）顯示在主視窗內容區的內嵌頁面。
/// 只負責呈現與轉送操作，實際的工程操作由主視窗處理。
/// </summary>
public partial class WelcomeHomeView : UserControl
{
    /// <summary>最近開啟專案卡片的顯示資料。</summary>
    public sealed class RecentCard
    {
        public required string Name { get; init; }
        public required string Path { get; init; }
        public string? WorkspaceName { get; init; }
        public DateTimeOffset LastOpenedUtc { get; init; }
        public ImageSource? Thumbnail { get; set; }

        public Visibility ThumbnailVisibility => Thumbnail is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility PlaceholderVisibility => Thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

        public string Tooltip =>
            $"專案：{Name}\n路徑：{Path}\n所屬工作區：{WorkspaceName ?? "（不在工作區內或找不到工作區描述檔）"}\n最近開啟：{LastOpenedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
    }

    public event Action? RequestWorkspaceManager;
    public event Action? RequestNewProject;
    public event Action? RequestOpenWorkspaceOrProject;
    public event Action? RequestOpenProject;
    public event Action? RequestReturnWorkspace;
    public event Action<string>? RequestOpenRecentProject;
    public event Action<string>? RequestRevealRecentProject;
    public event Action<string>? RequestRemoveRecentProject;
    public event Action? RequestCreateSyntheticSample;
    public event Action? RequestOpenSamplesFolder;
    public event Action? RequestShortcuts;
    public event Action? RequestVersionInfo;
    public event Action? RequestUserGuide;
    public event Action? RequestDeveloperDocs;
    public event Action? RequestPreferences;
    public event Action? RequestOpenDefaultProjectDirectory;

    public WelcomeHomeView()
    {
        InitializeComponent();
        LoadHeroImage();
    }

    /// <summary>
    /// 載入右側主視覺圖片。圖片不存在或無法解碼時只隱藏圖片，保留深色漸層背景，不讓程式崩潰。
    /// </summary>
    private void LoadHeroImage()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/VzAiStudio.App;component/Assets/welcome_hero.jpg", UriKind.Absolute);
            if (Application.GetResourceStream(uri) is null)
            {
                HeroImageHost.Visibility = Visibility.Collapsed;
                return;
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = uri;
            bmp.EndInit();
            bmp.Freeze();
            HeroImage.Source = bmp;
        }
        catch
        {
            HeroImage.Source = null;
            HeroImageHost.Visibility = Visibility.Collapsed;
        }
    }

    private void OnHeroImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        HeroImage.Source = null;
        HeroImageHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>是否顯示「返回工作區」按鈕（只有在仍有開啟中的工程時顯示）。</summary>
    public void SetReturnWorkspaceVisible(bool visible) =>
        ReturnWorkspaceButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>顯示固定預設專案目錄；若啟動時發生回退或錯誤，如實附上繁中警告。</summary>
    public void SetDefaultProjectDirectory(string directory, string? warning)
    {
        if (string.IsNullOrWhiteSpace(warning))
        {
            DefaultDirectoryText.Text = $"預設專案目錄：{directory}";
            DefaultDirectoryText.Foreground = (Brush)FindResource("WelcomeTextMutedBrush");
        }
        else
        {
            DefaultDirectoryText.Text = $"預設專案目錄：{directory}　（注意：{warning.Replace("`n", " ")}）";
            DefaultDirectoryText.Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0x8A, 0x4A));
        }
        DefaultDirectoryText.ToolTip = DefaultDirectoryText.Text;
    }

    private void OnOpenDefaultDirectoryClick(object sender, RoutedEventArgs e) => RequestOpenDefaultProjectDirectory?.Invoke();

    /// <summary>設定範例工程分頁的說明文字與 samples 資料夾狀態。</summary>
    public void SetSamplesInfo(string intro, string? samplesFolder)
    {
        SamplesIntroText.Text = intro;
        if (samplesFolder is null)
        {
            OpenSamplesFolderButton.IsEnabled = false;
            SamplesFolderText.Text = "本機找不到 samples 資料夾。";
        }
        else
        {
            OpenSamplesFolderButton.IsEnabled = true;
            SamplesFolderText.Text = samplesFolder;
        }
    }

    /// <summary>重新載入最近開啟專案卡片（縮圖於背景執行緒解碼，避免鎖住影像檔）。</summary>
    public async Task RefreshRecentAsync(MainViewModel vm)
    {
        var entries = vm.ListRecentProjects();
        var cards = entries.Select(e => new RecentCard
        {
            Name = string.IsNullOrWhiteSpace(e.Name) ? System.IO.Path.GetFileName(e.Path) : e.Name,
            Path = e.Path,
            WorkspaceName = FindWorkspaceName(e.Path),
            LastOpenedUtc = e.LastOpenedUtc
        }).ToList();

        RecentCards.ItemsSource = cards;
        RecentEmptyPanel.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var card in cards)
        {
            var path = card.Path;
            BitmapSource? thumb = null;
            try
            {
                thumb = await Task.Run(() => LoadThumbnail(path));
            }
            catch
            {
                thumb = null;
            }

            card.Thumbnail = thumb;
        }

        // 縮圖是一般屬性，重新指定 ItemsSource 以更新畫面。
        RecentCards.ItemsSource = null;
        RecentCards.ItemsSource = cards;
    }

    /// <summary>尋找專案上一層資料夾是否為工作區，回傳工作區名稱。</summary>
    private static string? FindWorkspaceName(string projectPath)
    {
        try
        {
            var parent = Directory.GetParent(projectPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
            if (parent is null) return null;
            var descriptor = System.IO.Path.Combine(parent.FullName, VzAiStudio.Core.Format.StudioFormat.WorkspaceDescriptorFileName);
            if (!File.Exists(descriptor)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(descriptor));
            if (doc.RootElement.TryGetProperty("name", out var name) || doc.RootElement.TryGetProperty("Name", out name))
                return name.GetString();
            return parent.Name;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 載入卡片縮圖：優先使用專案縮圖 thumbnail.png，其次使用專案 images 資料夾內第一張可解碼的影像。
    /// 以 DecodePixelWidth 降低解析度，並用 OnLoad 立即讀入，避免鎖檔。
    /// </summary>
    private static BitmapSource? LoadThumbnail(string projectPath)
    {
        if (!Directory.Exists(projectPath))
            return null;

        var candidates = new List<string>();
        var projectThumb = System.IO.Path.Combine(projectPath, VzAiStudio.Core.Format.StudioFormat.ThumbnailFileName);
        if (File.Exists(projectThumb))
            candidates.Add(projectThumb);

        var imagesDir = System.IO.Path.Combine(projectPath, VzAiStudio.Core.Format.StudioFormat.ImagesFolderName);
        if (Directory.Exists(imagesDir))
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff" };
            candidates.AddRange(Directory.EnumerateFiles(imagesDir)
                .Where(f => exts.Contains(System.IO.Path.GetExtension(f)))
                .OrderBy(f => System.IO.Path.GetFileName(f), StringComparer.OrdinalIgnoreCase));
        }

        foreach (var file in candidates)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.DecodePixelWidth = 320;
                bmp.UriSource = new Uri(file, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                // 影像損毀或格式不支援時改試下一張。
            }
        }

        return null;
    }

    private static RecentCard? CardFromMenu(object sender) =>
        ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget is Button b ? b.Tag as RecentCard : null;

    private void OnWorkspaceManagerClick(object sender, RoutedEventArgs e) => RequestWorkspaceManager?.Invoke();
    private void OnNewProjectClick(object sender, RoutedEventArgs e) => RequestNewProject?.Invoke();
    private void OnOpenWorkspaceOrProjectClick(object sender, RoutedEventArgs e) => RequestOpenWorkspaceOrProject?.Invoke();
    private void OnOpenProjectClick(object sender, RoutedEventArgs e) => RequestOpenProject?.Invoke();
    private void OnReturnWorkspaceClick(object sender, RoutedEventArgs e) => RequestReturnWorkspace?.Invoke();
    private void OnCreateSyntheticSampleClick(object sender, RoutedEventArgs e) => RequestCreateSyntheticSample?.Invoke();
    private void OnOpenSamplesFolderClick(object sender, RoutedEventArgs e) => RequestOpenSamplesFolder?.Invoke();
    private void OnShortcutsClick(object sender, RoutedEventArgs e) => RequestShortcuts?.Invoke();
    private void OnVersionInfoClick(object sender, RoutedEventArgs e) => RequestVersionInfo?.Invoke();
    private void OnUserGuideClick(object sender, RoutedEventArgs e) => RequestUserGuide?.Invoke();
    private void OnDeveloperDocsClick(object sender, RoutedEventArgs e) => RequestDeveloperDocs?.Invoke();
    private void OnPreferencesClick(object sender, RoutedEventArgs e) => RequestPreferences?.Invoke();

    private void OnRecentCardClick(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is RecentCard card)
            RequestOpenRecentProject?.Invoke(card.Path);
    }

    private void OnRecentOpenMenuClick(object sender, RoutedEventArgs e)
    {
        if (CardFromMenu(sender) is RecentCard card)
            RequestOpenRecentProject?.Invoke(card.Path);
    }

    private void OnRecentRevealMenuClick(object sender, RoutedEventArgs e)
    {
        if (CardFromMenu(sender) is RecentCard card)
            RequestRevealRecentProject?.Invoke(card.Path);
    }

    private void OnRecentRemoveMenuClick(object sender, RoutedEventArgs e)
    {
        if (CardFromMenu(sender) is RecentCard card)
            RequestRemoveRecentProject?.Invoke(card.Path);
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (RecentPanel is null || SamplesPanel is null)
            return;

        bool samples = SamplesTab.IsChecked == true;
        RecentPanel.Visibility = samples ? Visibility.Collapsed : Visibility.Visible;
        SamplesPanel.Visibility = samples ? Visibility.Visible : Visibility.Collapsed;
    }
}
