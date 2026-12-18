namespace RenPyLocalizationStudio.Core;

public sealed class ProjectAnalyzer
{
    private readonly RenPySourceParser _sourceParser = new();
    private readonly TlParser _tlParser = new();

    internal ProjectSnapshot Analyze(
        string projectRoot,
        string gameDirectory,
        string language,
        IReadOnlyList<(Utf8TextFile File, string RelativePath)> sourceFiles,
        IReadOnlyList<(Utf8TextFile File, string RelativePath)> translationFiles)
    {
        var snapshot = new ProjectSnapshot
        {
            ProjectRoot = projectRoot,
            GameDirectory = gameDirectory,
            Language = language
        };

        foreach (var source in sourceFiles)
        {
            try
            {
                snapshot.Sources.Add(_sourceParser.Parse(source.File, source.RelativePath));
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    "SOURCE_PARSE_FAILED",
                    exception.Message,
                    TextUtilities.NormalizePath(source.RelativePath)));
            }
        }

        foreach (var translation in translationFiles)
        {
            try
            {
                snapshot.TlDocuments.Add(_tlParser.Parse(translation.File, translation.RelativePath, language));
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    "TL_PARSE_FAILED",
                    exception.Message,
                    TextUtilities.NormalizePath(translation.RelativePath)));
            }
        }

        ProjectFlowAssemblyStage.Assemble(snapshot);
        DiagnoseDuplicateDialogueIdentifiers(snapshot);
        TranslationBindingStage.Bind(snapshot);
        foreach (var diagnostic in snapshot.Sources.SelectMany(source => source.Diagnostics)
                     .Concat(snapshot.TlDocuments.SelectMany(document => document.Diagnostics)))
        {
            snapshot.Diagnostics.Add(diagnostic);
        }

        return snapshot;
    }

    private static void DiagnoseDuplicateDialogueIdentifiers(ProjectSnapshot snapshot)
    {
        foreach (var group in snapshot.TranslationUnits
                     .Where(unit => unit.Kind == TranslationUnitKind.Dialogue && !string.IsNullOrWhiteSpace(unit.Identifier))
                     .GroupBy(unit => unit.Identifier!, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            foreach (var unit in group)
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    "DUPLICATE_DIALOGUE_ID",
                    $"dialogue 翻译 ID {group.Key} 存在重复定义，保存前必须修复。",
                    unit.RelativeTlPath,
                    unit.HeaderLine,
                    DiagnosticCategory.Parsing,
                    "请在 Ren’Py 源码或 tl 文件中消除重复 translate ID。"));
            }
        }
    }
}
