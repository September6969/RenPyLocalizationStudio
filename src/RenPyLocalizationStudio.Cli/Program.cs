using System.Text;
using System.Text.Json;
using RenPyLocalizationStudio.Core.Agent;
using RenPyLocalizationStudio.Core.Services;

Console.OutputEncoding = new UTF8Encoding(false);
const string help = """
    rls analyze PROJECT LANGUAGE
    rls agent export PROJECT LANGUAGE DESTINATION [--revise] [--budget N] [--source LANGUAGE]
    rls agent status JOB
    rls agent next JOB
    rls agent validate PROJECT LANGUAGE JOB RESULTS.jsonl
    rls agent submit PROJECT LANGUAGE JOB RESULTS.jsonl
    rls agent import PROJECT LANGUAGE JOB PACKAGE

    所有命令支持 --timeout SECONDS。导出目标为新文件夹或 .zip。
    validate 预览变更；submit 保存待审提案。标准输出为 JSON，错误写入标准错误。
    退出码：0 成功，2 参数错误，3 数据或校验失败，4 文件访问失败，130 已取消。
    """;
if (args.Length == 0 || args.Contains("--help"))
{
    Console.WriteLine(help);
    return args.Length == 0 ? 2 : 0;
}
var registry = AgentJob.DefaultRegistry;
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
try
{
    var arguments = args.ToList();
    string? Option(string key)
    {
        var i = arguments.IndexOf(key);
        if (i < 0) return null;
        if (i + 1 == arguments.Count) throw new ArgumentException("缺少参数 " + key);
        var value = arguments[i + 1];
        arguments.RemoveRange(i, 2);
        return value;
    }
    int Number(string value, int min, int max) =>
        int.TryParse(value, out var number) && number >= min && number <= max ? number : throw new ArgumentException("数值超出范围。");
    if (Option("--timeout") is { } timeout) cancel.CancelAfter(TimeSpan.FromSeconds(Number(timeout, 1, 86400)));
    var export = arguments.Take(2).SequenceEqual(new[] { "agent", "export" });
    var budget = export ? Number(Option("--budget") ?? "6000", 128, 1_000_000) : 0;
    var source = export ? Option("--source") ?? "und" : "und";
    var revise = export && arguments.Remove("--revise");
    object output;
    var exitCode = 0;
    if (arguments is ["agent", "status" or "next", var id])
        output = new AgentJob(registry, Guid.Parse(id)).Status(arguments[1] == "next");
    else
    {
        var analyze = arguments is ["analyze", _, _];
        var review = arguments is ["agent", "validate" or "submit" or "import", _, _, _, _];
        if (!analyze && !(export && arguments.Count == 5) && !review) throw new ArgumentException(help);
        var offset = analyze ? 1 : 2;
        var service = new ProjectAnalysisService(new FileSystemService());
        var analysis = await service.ExecuteAsync(new(arguments[offset], arguments[offset + 1]), new SilentProgress(), cancel.Token);
        cancel.Token.ThrowIfCancellationRequested();
        if (!analysis.IsSuccess || analysis.Value is not { } snapshot)
            throw new InvalidDataException(string.Join(Environment.NewLine, analysis.Diagnostics.Select(d => d.Message)));
        if (analyze) output = new { snapshot.Language, sources = snapshot.Sources.Count, units = snapshot.TranslationUnits.Count(), analysis.Diagnostics };
        else if (export) output = AgentPackage.Export(snapshot, arguments[4], registry, budget, revise, source, cancel.Token);
        else
        {
            var job = new AgentJob(registry, Guid.Parse(arguments[4]));
            var result = arguments[1] == "import" ? AgentResultPackage.Import(snapshot, job, arguments[5], cancel.Token)
                : job.Review(snapshot, arguments[5], arguments[1] == "submit", cancel.Token);
            output = result;
            if (result.Errors.Count > 0) exitCode = 3;
        }
    }
    Console.WriteLine(JsonSerializer.Serialize(output, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    return exitCode;
}
catch (OperationCanceledException) { return 130; }
catch (Exception e) when (e is ArgumentException or FormatException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = e.Message }));
    return e is ArgumentException or FormatException ? 2 : e is IOException or UnauthorizedAccessException ? 4 : 3;
}

internal sealed class SilentProgress : IProgress<ToolOperationProgress>
{
    public void Report(ToolOperationProgress value) { }
}
