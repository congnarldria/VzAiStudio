using System.Windows;
using System.Windows.Controls;
using VzAiStudio.Core.Judgment;
using VzAiStudio.Core.Services;

namespace VzAiStudio.App.Views;

/// <summary>判定標準函數庫管理視窗：新增、命名、編輯、刪除、註冊／取消註冊。</summary>
public partial class JudgmentFunctionLibraryWindow : Window
{
    private readonly StudioSession _session;
    private JudgmentFunctionLibraryDocument _document;

    public JudgmentFunctionLibraryWindow(StudioSession session)
    {
        InitializeComponent();
        _session = session;
        _document = session.JudgmentFunctions.LoadShared();
        Reload();
    }

    public JudgmentFunctionLibraryDocument Document => _document;

    private void Reload()
    {
        FunctionList.Items.Clear();
        foreach (var fn in _document.Functions)
            FunctionList.Items.Add(new FunctionItem(fn));
        if (FunctionList.Items.Count > 0)
            FunctionList.SelectedIndex = 0;
    }

    private JudgmentLibraryFunction? Selected =>
        (FunctionList.SelectedItem as FunctionItem)?.Function;

    private void OnSelected(object sender, SelectionChangedEventArgs e)
    {
        var fn = Selected;
        SourceBox.Text = fn?.Source ?? "";
        MetaText.Text = fn is null
            ? "尚未選取函數。"
            : $"{fn.Name}　{(fn.Registered ? "已註冊" : "未註冊")}";
    }

    private void Persist()
    {
        _session.JudgmentFunctions.SaveShared(_document);
        if (_session.ActiveProject is not null)
            JudgmentFunctionLibrary.SaveProjectSnapshot(_session.ActiveProject.RootPath, _document);
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var input = new TextInputDialog("新增判定函數", "請輸入 C# 函數名稱：", "IsCustomNg") { Owner = this };
        if (input.ShowDialog() != true)
            return;
        try
        {
            _session.JudgmentFunctions.Add(_document, input.Value,
                $"public static bool {input.Value}(JudgmentSample sample)\n{{\n    return sample.GetRegions(\"分割-1\").Count > 0;\n}}\n");
            Persist();
            Reload();
        }
        catch (Exception ex)
        {
            new NoticeDialog("新增失敗", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnRename(object sender, RoutedEventArgs e)
    {
        var fn = Selected;
        if (fn is null) return;
        var input = new TextInputDialog("重新命名", "請輸入新的函數名稱：", fn.Name) { Owner = this };
        if (input.ShowDialog() != true) return;
        try
        {
            _session.JudgmentFunctions.Rename(_document, fn.Id, input.Value);
            Persist();
            Reload();
        }
        catch (Exception ex)
        {
            new NoticeDialog("重新命名失敗", ex.Message, isError: true) { Owner = this }.ShowDialog();
        }
    }

    private void OnSaveSource(object sender, RoutedEventArgs e)
    {
        var fn = Selected;
        if (fn is null) return;
        _session.JudgmentFunctions.UpdateSource(_document, fn.Id, SourceBox.Text);
        Persist();
        Reload();
    }

    private void OnRegister(object sender, RoutedEventArgs e) => SetRegistered(true);
    private void OnUnregister(object sender, RoutedEventArgs e) => SetRegistered(false);

    private void SetRegistered(bool registered)
    {
        var fn = Selected;
        if (fn is null) return;
        _session.JudgmentFunctions.SetRegistered(_document, fn.Id, registered);
        Persist();
        Reload();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        var fn = Selected;
        if (fn is null) return;
        _session.JudgmentFunctions.Delete(_document, fn.Id);
        Persist();
        Reload();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private sealed class FunctionItem
    {
        public FunctionItem(JudgmentLibraryFunction function) => Function = function;
        public JudgmentLibraryFunction Function { get; }
        public string Display => Function.Name + (Function.Registered ? "（已註冊）" : "（未註冊）");
    }
}
