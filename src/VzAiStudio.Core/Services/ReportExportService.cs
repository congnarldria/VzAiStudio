using System.Globalization;
using System.Text;
using VzAiStudio.Core.Factory;
using VzAiStudio.Core.Flow;
using VzAiStudio.Core.Models;

namespace VzAiStudio.Core.Services;

public sealed class ReportExportRequest
{
    public string ProjectName { get; set; } = "";
    public string ModuleName { get; set; } = "";
    public string TypeId { get; set; } = "";
    public string FilterSummary { get; set; } = "未套用篩選";
    public IReadOnlyList<FactoryImageRecord> Images { get; set; } = Array.Empty<FactoryImageRecord>();
    public IReadOnlyList<FactoryImageResult> Results { get; set; } = Array.Empty<FactoryImageResult>();
    public IReadOnlyList<FactoryStatRow> Statistics { get; set; } = Array.Empty<FactoryStatRow>();
    public FactoryConfusionMatrix? Confusion { get; set; }
}

public sealed class ReportExportResult
{
    public required string HtmlPath { get; init; }
    public required string CsvPath { get; init; }
}

/// <summary>
/// 純 C# 匯出 HTML 報表與 CSV 明細，不依賴外部授權套件。
/// </summary>
public sealed class ReportExportService
{
    public ReportExportResult Export(string outputDirectory, ReportExportRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Directory.CreateDirectory(outputDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var htmlPath = Path.Combine(outputDirectory, $"vz-report-{stamp}.html");
        var csvPath = Path.Combine(outputDirectory, $"vz-report-{stamp}.csv");
        File.WriteAllText(htmlPath, BuildHtml(request), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.WriteAllText(csvPath, BuildCsv(request), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new ReportExportResult { HtmlPath = htmlPath, CsvPath = csvPath };
    }

    public ReportExportRequest BuildFromProject(OpenProjectState project, FlowNodeRecord? node, FactoryModeService factory)
    {
        var catalog = factory.LoadCatalog(project.RootPath);
        var results = factory.LoadResults(project.RootPath);
        var typeId = node?.TypeId ?? "";
        var items = results.Results.SelectMany(r => r.Items).ToList();
        return new ReportExportRequest
        {
            ProjectName = project.Document.Name,
            ModuleName = node?.DisplayName ?? "全部模組",
            TypeId = typeId,
            FilterSummary = "工廠／專案目前結果",
            Images = catalog.Images.Count > 0
                ? catalog.Images
                : project.Catalog.Images.Select(i => new FactoryImageRecord
                {
                    Id = i.Id,
                    FileName = i.FileName,
                    Inferred = false
                }).ToList(),
            Results = results.Results,
            Statistics = FactoryStatisticsEngine.Build(typeId, items),
            Confusion = FactoryConfusionEngine.Build(
                catalog.Images.Count > 0 ? catalog.Images : project.Catalog.Images.Select(i => new FactoryImageRecord { Id = i.Id, FileName = i.FileName }).ToList(),
                results.Results,
                null,
                regionLevel: false,
                probability: false)
        };
    }

    private static string BuildHtml(ReportExportRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"zh-Hant\"><head><meta charset=\"utf-8\"/>");
        sb.AppendLine("<title>VzAiStudio 報表</title>");
        sb.AppendLine("<style>body{font-family:'Microsoft JhengHei',sans-serif;background:#1b1f24;color:#e8edf2;padding:24px;}table{border-collapse:collapse;width:100%;margin:12px 0;}th,td{border:1px solid #3a4450;padding:6px 8px;text-align:left;}h1,h2{color:#7ec8ff;} .muted{color:#9aa7b5;}</style></head><body>");
        sb.AppendLine("<h1>VzAiStudio 驗證報表</h1>");
        sb.AppendLine("<p class=\"muted\">本報表由 VzAiStudio 產生，與阿丘 AIDI 報表格式無關，也不讀取 .vfmodel。</p>");
        sb.AppendLine($"<p>專案：{Html(request.ProjectName)}　模組：{Html(request.ModuleName)}　產出時間：{DateTime.Now:yyyy-MM-dd HH:mm:ss}</p>");
        sb.AppendLine($"<p>篩選條件：{Html(request.FilterSummary)}</p>");

        int inferred = request.Images.Count(i => i.Inferred);
        int ok = request.Images.Count(i => i.Inferred && i.PredictedOk);
        int ng = request.Images.Count(i => i.Inferred && !i.PredictedOk);
        sb.AppendLine("<h2>摘要指標</h2><table><tr><th>影像數</th><th>已推理</th><th>預測 OK</th><th>預測 NG</th></tr>");
        sb.AppendLine($"<tr><td>{request.Images.Count}</td><td>{inferred}</td><td>{ok}</td><td>{ng}</td></tr></table>");

        sb.AppendLine("<h2>結果統計</h2><table><tr><th>維度</th><th>鍵</th><th>數量</th><th>最小</th><th>最大</th><th>平均</th></tr>");
        if (request.Statistics.Count == 0)
            sb.AppendLine("<tr><td colspan=\"6\">尚無統計資料</td></tr>");
        foreach (var row in request.Statistics)
            sb.AppendLine($"<tr><td>{Html(row.Dimension)}</td><td>{Html(row.Key)}</td><td>{row.Count}</td><td>{row.Min:0.###}</td><td>{row.Max:0.###}</td><td>{row.Mean:0.###}</td></tr>");
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>預測混淆矩陣（僅預測軸）</h2><table><tr>");
        if (request.Confusion is null || request.Confusion.PredictedLabels.Count == 0)
        {
            sb.AppendLine("<th>尚無預測資料</th></tr>");
        }
        else
        {
            foreach (var label in request.Confusion.PredictedLabels)
                sb.Append($"<th>{Html(label)}</th>");
            sb.AppendLine("</tr><tr>");
            foreach (var value in request.Confusion.Values)
                sb.Append($"<td>{value:0.###}</td>");
            sb.AppendLine("</tr>");
        }
        sb.AppendLine("</table>");

        sb.AppendLine("<h2>逐圖明細</h2><table><tr><th>檔名</th><th>已推理</th><th>預測</th><th>OK/NG</th><th>得分</th><th>面積</th><th>檢出數</th></tr>");
        foreach (var image in request.Images)
        {
            sb.AppendLine($"<tr><td>{Html(image.FileName)}</td><td>{(image.Inferred ? "是" : "否")}</td><td>{Html(image.PredictedClass)}</td><td>{(image.Inferred ? (image.PredictedOk ? "OK" : "NG") : "--")}</td><td>{image.MaxScore:0.###}</td><td>{image.TotalArea:0.###}</td><td>{image.DetectCount}</td></tr>");
        }
        sb.AppendLine("</table></body></html>");
        return sb.ToString();
    }

    private static string BuildCsv(ReportExportRequest request)
    {
        var sb = new StringBuilder();
        sb.AppendLine("檔名,已推理,預測類別,預測OK,最大得分,總面積,檢出數");
        foreach (var image in request.Images)
        {
            sb.AppendLine(string.Join(',',
                Csv(image.FileName),
                image.Inferred ? "是" : "否",
                Csv(image.PredictedClass),
                image.Inferred ? (image.PredictedOk ? "OK" : "NG") : "",
                image.MaxScore.ToString("0.###", CultureInfo.InvariantCulture),
                image.TotalArea.ToString("0.###", CultureInfo.InvariantCulture),
                image.DetectCount.ToString(CultureInfo.InvariantCulture)));
        }

        sb.AppendLine();
        sb.AppendLine("維度,鍵,數量,最小,最大,平均");
        foreach (var row in request.Statistics)
        {
            sb.AppendLine(string.Join(',',
                Csv(row.Dimension), Csv(row.Key), row.Count,
                row.Min.ToString("0.###", CultureInfo.InvariantCulture),
                row.Max.ToString("0.###", CultureInfo.InvariantCulture),
                row.Mean.ToString("0.###", CultureInfo.InvariantCulture)));
        }

        return sb.ToString();
    }

    private static string Html(string? text) =>
        System.Net.WebUtility.HtmlEncode(text ?? "");

    private static string Csv(string? text)
    {
        var value = text ?? "";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        return value;
    }
}
