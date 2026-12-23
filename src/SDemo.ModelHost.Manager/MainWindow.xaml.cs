using System.Data;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SDemo.ModelHost.Contracts;
using SDemo.ModelHost.Core;
using SDemo.ModelHost.Host;

namespace SDemo.ModelHost.Manager;

public partial class MainWindow : Window
{
    private ModelHostInstance? _instance;
    private ModelHostModelRepository? _repo;
    private string _tag = "overview";

    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => StartService();
        Closed += (_, _) => _instance?.Dispose();
    }

    private void StartService()
    {
        try
        {
            _instance = ModelHostRuntimeLauncher.Start(log: null);
            _repo = new ModelHostModelRepository(_instance.LocalDataDirectory);
            StatusText.Text = "运行中";
            StatusPill.Background = System.Windows.Media.Brushes.LightGreen;
            StatusText.Foreground = System.Windows.Media.Brushes.DarkGreen;
            BaseUrlBox.Text = _instance.Server.BaseUrl;
            ApiBaseBox.Text = _instance.Server.BaseUrl + "/v1";
            AdminUrlBox.Text = _instance.AdminUrl;
            AdminTokenBox.Text = _instance.AdminToken;
            DataDirBox.Text = _instance.DataDirectory;
            LocalDirBox.Text = _instance.LocalDataDirectory;
            LoadAll();
        }
        catch (Exception ex)
        {
            StatusText.Text = "启动失败";
            StatusText.Foreground = System.Windows.Media.Brushes.DarkRed;
            MessageBox.Show(this, $"ModelHost 启动失败：{ex.Message}", "ModelHost", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadAll();

    private void OpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (_instance is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(_instance.AdminUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "打开管理台失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopyToken_Click(object sender, RoutedEventArgs e)
    {
        if (_instance is null) return;
        try
        {
            Clipboard.SetText(_instance.AdminToken);
            StatusText.Text = "已复制 token";
        }
        catch (Exception)
        {
            // ignore clipboard contention
        }
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is ListBoxItem item && item.Tag is string tag)
        {
            _tag = tag;
            PanelOverview.Visibility = tag == "overview" ? Visibility.Visible : Visibility.Collapsed;
            PanelAliases.Visibility = tag == "aliases" ? Visibility.Visible : Visibility.Collapsed;
            PanelModels.Visibility = tag == "models" ? Visibility.Visible : Visibility.Collapsed;
            PanelJobs.Visibility = tag == "jobs" ? Visibility.Visible : Visibility.Collapsed;
            PanelAudit.Visibility = tag == "audit" ? Visibility.Visible : Visibility.Collapsed;
            PanelUsage.Visibility = tag == "usage" ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void VerifyModels_Click(object sender, RoutedEventArgs e)
    {
        if (_repo is null) return;
        var entries = _repo.List();
        var failed = 0;
        var details = new List<string>();
        foreach (var entry in entries)
        {
            var (ok, detail) = _repo.Verify(entry.Id);
            if (!ok) failed++;
            details.Add($"{(ok ? "✓" : "✗")} {entry.Id}: {detail}");
        }

        MessageBox.Show(this,
            entries.Count == 0 ? "模型清单为空。" : string.Join(Environment.NewLine, details.Take(30)) + (failed > 0 ? $"\n\n失败 {failed} 项" : "\n\n全部通过"),
            "模型仓校验", MessageBoxButton.OK, failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        LoadModels();
    }

    private void LoadAll()
    {
        if (_instance is null) return;
        try
        {
            var store = _instance.Store;
            var aliases = store.ListAliases();
            var usage = store.GetUsageSummary(30);
            var jobs = store.ListJobs();
            var models = _repo!.List();
            AliasCount.Text = aliases.Count.ToString();
            ModelCount.Text = models.Count.ToString();
            JobCount.Text = jobs.Count.ToString();
            CallCount.Text = usage.Sum(u => u.Calls).ToString();
            LoadAliases();
            LoadModels();
            LoadJobs();
            LoadAudit();
            LoadUsage();
        }
        catch (Exception ex)
        {
            StatusText.Text = "刷新失败";
            MessageBox.Show(this, ex.Message, "刷新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LoadAliases()
    {
        if (_instance is null) return;
        var table = new DataTable();
        table.Columns.Add("别名"); table.Columns.Add("后端"); table.Columns.Add("模式");
        table.Columns.Add("能力"); table.Columns.Add("设备"); table.Columns.Add("模型 / 上游模型");
        table.Columns.Add("允许应用"); table.Columns.Add("超时(s)");
        foreach (var a in _instance.Store.ListAliases())
        {
            table.Rows.Add(
                a.Id,
                a.Backend,
                a.Backend == ModelHostConstants.BackendLocal ? a.LocalMode ?? "chat" : "cloud",
                string.Join(",", a.Capabilities),
                a.Backend == ModelHostConstants.BackendLocal
                    ? $"{a.LocalDevice ?? "auto"}{(string.IsNullOrWhiteSpace(a.LocalOpenVinoDevice) ? "" : $" / {a.LocalOpenVinoDevice}")}"
                    : providerShort(a.ProviderId),
                a.Backend == ModelHostConstants.BackendLocal ? a.LocalModelPath ?? "" : $"{a.ProviderId} / {a.UpstreamModel}",
                string.Join(",", _instance.Store.ListAliasAcl(a.Id)),
                a.TimeoutSeconds);
        }

        AliasesGrid.ItemsSource = table.DefaultView;
    }

    private static string providerShort(string? providerId) => providerId ?? "";

    private void LoadModels()
    {
        var table = new DataTable();
        table.Columns.Add("id"); table.Columns.Add("文件"); table.Columns.Add("大小"); table.Columns.Add("存在");
        table.Columns.Add("sha256"); table.Columns.Add("mmproj"); table.Columns.Add("下载地址");
        foreach (var m in _repo!.List())
        {
            var exists = File.Exists(Path.Combine(_repo.ModelsDirectory, m.FileName));
            table.Rows.Add(m.Id, m.FileName, m.SizeBytes, exists ? "✓" : "✗", m.Sha256, m.MmprojFileName ?? "", m.Url ?? "");
        }

        ModelsGrid.ItemsSource = table.DefaultView;
    }

    private void LoadJobs()
    {
        if (_instance is null) return;
        var table = new DataTable();
        table.Columns.Add("id"); table.Columns.Add("appId"); table.Columns.Add("类型"); table.Columns.Add("模型");
        table.Columns.Add("状态"); table.Columns.Add("进度"); table.Columns.Add("创建时间"); table.Columns.Add("过期时间"); table.Columns.Add("错误");
        foreach (var j in _instance.Store.ListJobs())
        {
            table.Rows.Add(j.Id, j.AppId, j.Kind, j.AliasId, j.Status,
                j.Progress?.ToString("0.###") ?? "", j.CreatedAt, j.ExpiresAt ?? "", j.ErrorCode ?? "");
        }

        JobsGrid.ItemsSource = table.DefaultView;
    }

    private void LoadAudit()
    {
        if (_instance is null) return;
        var table = new DataTable();
        table.Columns.Add("时间"); table.Columns.Add("appId"); table.Columns.Add("别名"); table.Columns.Add("后端");
        table.Columns.Add("状态"); table.Columns.Add("错误码"); table.Columns.Add("tokens"); table.Columns.Add("音频秒");
        table.Columns.Add("字节入/出"); table.Columns.Add("耗时ms"); table.Columns.Add("费用");
        foreach (var a in _instance.Store.ListAudit(200))
        {
            table.Rows.Add(a.CreatedAt, a.AppId, a.AliasId ?? "", a.Backend ?? "", a.Status, a.ErrorCode ?? "",
                a.TotalTokens?.ToString() ?? "", a.AudioSeconds?.ToString("0.###") ?? "",
                $"{a.BytesIn}/{a.BytesOut}", a.DurationMs, a.CostCny?.ToString("0.####") ?? "null");
        }

        AuditGrid.ItemsSource = table.DefaultView;
    }

    private void LoadUsage()
    {
        if (_instance is null) return;
        var table = new DataTable();
        table.Columns.Add("appId"); table.Columns.Add("别名"); table.Columns.Add("调用");
        table.Columns.Add("prompt"); table.Columns.Add("completion"); table.Columns.Add("total");
        table.Columns.Add("音频秒"); table.Columns.Add("字节入"); table.Columns.Add("字节出"); table.Columns.Add("费用");
        foreach (var u in _instance.Store.GetUsageSummary(30))
        {
            table.Rows.Add(u.AppId, u.AliasId ?? "", u.Calls, u.PromptTokens, u.CompletionTokens, u.TotalTokens,
                u.AudioSeconds.ToString("0.###"), u.BytesIn, u.BytesOut, u.CostCny?.ToString("0.####") ?? "null");
        }

        UsageGrid.ItemsSource = table.DefaultView;
    }
}
