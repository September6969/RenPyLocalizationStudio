namespace RenPyLocalizationStudio.Core;

/// <summary>将本次分析中的翻译定位到现有图节点并生成共享字符串引用。</summary>
internal static class TranslationBindingStage
{
    public static void Bind(ProjectSnapshot snapshot)
    {
        BindUnits(snapshot);
        BuildSharedStrings(snapshot);

        foreach (var unit in snapshot.TranslationUnits.Where(unit => unit.IsUnboundFlowTranslation))
        {
            snapshot.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Info,
                "UNBOUND_TRANSLATION",
                $"翻译块未绑定：{unit.Identifier}",
                unit.RelativeTlPath,
                unit.HeaderLine));
        }
    }

    private static void BindUnits(ProjectSnapshot snapshot)
    {
        var sourcesByPath = snapshot.Sources.ToDictionary(source => source.RelativePath, StringComparer.OrdinalIgnoreCase);
        var indexes = new Dictionary<SourceDocument, SourceBindingIndex>();
        var rootName = Path.GetFileName(snapshot.ProjectRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var rootIsGame = string.Equals(rootName, "game", StringComparison.OrdinalIgnoreCase);
        var gameMarker = rootName + "/game/";

        foreach (var unit in snapshot.TranslationUnits)
        {
            if (unit.SourcePath is null || unit.SourceLine is not int line)
            {
                continue;
            }

            var normalizedPath = NormalizeSourcePath(unit.SourcePath, rootIsGame, gameMarker);
            if (!sourcesByPath.TryGetValue(normalizedPath, out var source))
            {
                continue;
            }

            if (!indexes.TryGetValue(source, out var index))
            {
                index = new SourceBindingIndex(source);
                indexes.Add(source, index);
            }

            var bound = index.FindExact(unit, line);
            if (bound is null && unit.Kind == TranslationUnitKind.String && unit.OldText is not null)
            {
                var (candidate, ambiguous) = index.FindFallback(FlowNodeKind.Choice, unit.OldText);
                bound = candidate;
                if (ambiguous)
                {
                    snapshot.Diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Warning,
                        "AMBIGUOUS_BINDING",
                        $"字符串条目 {unit.OldText} 的行号已失效，且同一源码文件内存在多个菜单候选。",
                        unit.RelativeTlPath,
                        unit.HeaderLine));
                }
            }

            if (bound is null && unit.Kind == TranslationUnitKind.Dialogue && unit.OriginalStatement is not null)
            {
                var originalText = TextUtilities.ExtractLastQuotedString(unit.OriginalStatement);
                var (candidate, ambiguous) = index.FindFallback(FlowNodeKind.Dialogue, originalText);
                bound = candidate;
                if (ambiguous)
                {
                    snapshot.Diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Warning,
                        "AMBIGUOUS_BINDING",
                        $"翻译块 {unit.Identifier} 的行号已失效，且原文存在多个候选位置。",
                        unit.RelativeTlPath,
                        unit.HeaderLine));
                }
            }

            unit.BoundNode = bound;
            unit.SourceKind = index.IsScreenLine(line)
                ? StringSourceKind.Screen
                : bound?.Kind == FlowNodeKind.Choice ? StringSourceKind.Menu : StringSourceKind.Other;
        }
    }

    private static string NormalizeSourcePath(string sourcePath, bool rootIsGame, string gameMarker)
    {
        const string GamePrefix = "game/";
        var normalized = TextUtilities.NormalizePath(sourcePath);
        if (normalized.StartsWith(GamePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return rootIsGame ? normalized[GamePrefix.Length..] : normalized;
        }

        var index = normalized.IndexOf(gameMarker, StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? normalized[(index + gameMarker.Length - GamePrefix.Length)..] : normalized;
    }

    private static void BuildSharedStrings(ProjectSnapshot snapshot)
    {
        var groups = snapshot.TranslationUnits
            .Where(unit => unit.Kind == TranslationUnitKind.String && unit.OldText is not null)
            .GroupBy(unit => unit.OldText!, StringComparer.Ordinal)
            .ToArray();
        if (groups.Length == 0)
        {
            return;
        }

        var oldValues = groups.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        // Lookups retain input order. Only index texts actually referenced by the translation.
        var choices = snapshot.Graph.Nodes
            .Where(node => node.Kind == FlowNodeKind.Choice &&
                node.OriginalText is not null && oldValues.Contains(node.OriginalText))
            .ToLookup(node => node.OriginalText!, StringComparer.Ordinal);
        var occurrences = snapshot.Sources.SelectMany(source => source.StringOccurrences)
            .Where(occurrence => oldValues.Contains(occurrence.Text))
            .ToLookup(occurrence => occurrence.Text, StringComparer.Ordinal);

        foreach (var group in groups)
        {
            var entry = new SharedStringEntry
            {
                Language = snapshot.Language,
                OldText = group.Key
            };
            entry.Definitions.AddRange(group);
            var firstTranslation = entry.Definitions[0].TranslationText;
            entry.HasConflict = entry.Definitions.Exists(unit =>
                !string.Equals(unit.TranslationText, firstTranslation, StringComparison.Ordinal));
            entry.LoadTranslation(firstTranslation ?? string.Empty);

            foreach (var definition in entry.Definitions)
            {
                entry.References.Add(new TranslationBinding(
                    definition,
                    definition.BoundNode,
                    definition.SourcePath ?? definition.RelativeTlPath,
                    definition.SourceLine ?? definition.HeaderLine,
                    definition.SourceKind));
            }

            AppendSourceReferences(entry.References, choices[group.Key], occurrences[group.Key]);

            if (entry.HasConflict)
            {
                snapshot.Diagnostics.Add(new Diagnostic(
                    DiagnosticSeverity.Error,
                    "DUPLICATE_STRING_CONFLICT",
                    $"相同 old 存在冲突译文：{group.Key}"));
            }

            snapshot.SharedStrings.Add(entry);
        }
    }

    private static void AppendSourceReferences(
        List<TranslationBinding> references,
        IEnumerable<FlowNode> choices,
        IEnumerable<SourceStringOccurrence> occurrences)
    {
        // Avoid allocating two sets for the common one-definition, one-reference entry.
        // For large groups switch to indexed membership instead of repeatedly scanning the list.
        const int IndexThreshold = 8;
        HashSet<string?>? nodeIds = null;
        foreach (var choice in choices)
        {
            if (nodeIds is null && references.Count >= IndexThreshold)
            {
                nodeIds = references.Select(reference => reference.Node?.Id).ToHashSet(StringComparer.Ordinal);
            }

            if (nodeIds?.Add(choice.Id) ?? !references.Exists(reference => reference.Node?.Id == choice.Id))
            {
                references.Add(new TranslationBinding(null, choice, choice.Region.RelativePath, choice.Region.StartLine, StringSourceKind.Menu));
            }
        }

        // Occurrences use a different key: the original, ordinal path and line, not a node ID.
        HashSet<(string Path, int Line)>? locations = null;
        foreach (var occurrence in occurrences)
        {
            var location = (occurrence.Region.RelativePath, occurrence.Region.StartLine);
            if (locations is null && references.Count >= IndexThreshold)
            {
                locations = references.Select(reference => (reference.SourcePath, reference.SourceLine)).ToHashSet();
            }

            if (locations?.Add(location) ?? !references.Exists(reference =>
                reference.SourcePath == location.RelativePath && reference.SourceLine == location.StartLine))
            {
                references.Add(new TranslationBinding(null, null, location.RelativePath, location.StartLine, occurrence.SourceKind));
            }
        }
    }

    private sealed class SourceBindingIndex
    {
        private readonly SourceDocument _source;
        private readonly Dictionary<int, FlowNode> _dialogueByLine = new();
        private readonly Dictionary<(int Line, string? Text), FlowNode> _choiceByLineAndText = new();
        private readonly (int Start, int FurthestEnd)[] _screenCoverage;
        private Dictionary<(FlowNodeKind Kind, string? Text), FlowNode?>? _fallback;

        public SourceBindingIndex(SourceDocument source)
        {
            _source = source;
            foreach (var node in source.Graph.Nodes)
            {
                // TryAdd keeps the first original node at a line, exactly as the linear search did.
                if (node.Kind == FlowNodeKind.Dialogue)
                {
                    _dialogueByLine.TryAdd(node.Region.StartLine, node);
                }
                else if (node.Kind == FlowNodeKind.Choice)
                {
                    _choiceByLineAndText.TryAdd((node.Region.StartLine, node.OriginalText), node);
                }
            }

            _screenCoverage = IndexScreenCoverage(source.ScreenRegions);
        }

        public FlowNode? FindExact(TranslationUnit unit, int line) =>
            unit.Kind == TranslationUnitKind.String
                ? _choiceByLineAndText.GetValueOrDefault((line, unit.OldText))
                : _dialogueByLine.GetValueOrDefault(line);

        public (FlowNode? Node, bool Ambiguous) FindFallback(FlowNodeKind kind, string? text)
        {
            // Build only if an otherwise bindable unit actually missed its line.
            _fallback ??= IndexFallback(_source.Graph.Nodes);
            return _fallback.TryGetValue((kind, text), out var node)
                ? (node, node is null)
                : (null, false);
        }

        private static Dictionary<(FlowNodeKind Kind, string? Text), FlowNode?> IndexFallback(IEnumerable<FlowNode> nodes)
        {
            var index = new Dictionary<(FlowNodeKind Kind, string? Text), FlowNode?>();
            foreach (var node in nodes)
            {
                if (node.Kind is not (FlowNodeKind.Dialogue or FlowNodeKind.Choice))
                {
                    continue;
                }

                // Tuple text equality is ordinal. Null values in the map mean multiple candidates,
                // whereas a missing key means none; a null text is also a valid lookup key.
                var key = (node.Kind, node.OriginalText);
                if (!index.TryAdd(key, node))
                {
                    index[key] = null;
                }
            }
            return index;
        }

        private static (int Start, int FurthestEnd)[] IndexScreenCoverage(IReadOnlyList<SourceRegion> regions)
        {
            var coverage = new (int Start, int FurthestEnd)[regions.Count];
            var furthestEnd = int.MinValue;
            var index = 0;
            foreach (var region in regions.OrderBy(region => region.StartLine))
            {
                furthestEnd = Math.Max(furthestEnd, region.EndLine);
                coverage[index++] = (region.StartLine, furthestEnd);
            }
            return coverage;
        }

        public bool IsScreenLine(int line)
        {
            var low = 0;
            var high = _screenCoverage.Length;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (_screenCoverage[mid].Start <= line)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            // The furthest end among regions starting on/before the line handles overlaps.
            return low > 0 && _screenCoverage[low - 1].FurthestEnd >= line;
        }
    }
}
