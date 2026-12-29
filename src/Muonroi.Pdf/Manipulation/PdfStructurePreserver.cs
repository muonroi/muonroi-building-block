// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Manipulation;

namespace Muonroi.Pdf.Manipulation;

/// <summary>
/// Preserves document structure that page copying alone would lose or break:
/// outlines/bookmarks, named destinations, AcroForm fields and link
/// annotations, remapping page references to the output pages.
///
/// Rules (deterministic, documented in release notes):
/// - Outlines from every input are concatenated in input order; destinations
///   are remapped by page offset. Items pointing at pages that are not part
///   of the output are dropped and their children promoted.
/// - Named destinations are merged into one name tree. On a name collision
///   the later document's destination is renamed <c>name (2)</c>,
///   <c>name (3)</c>, … and references from that document are rewritten.
///   Destinations to excluded pages are dropped, as are references to them.
/// - AcroForm root fields are merged; root-name collisions are renamed the
///   same way (<c>customer</c> → <c>customer (2)</c>, so
///   <c>customer.name</c> becomes <c>customer (2).name</c>). Widget
///   annotations stay attached to their fields and pages. /XFA is dropped;
///   /DA, /DR, /Q come from the first input that has an AcroForm.
/// - Link annotations keep internal GoTo (direct or named) and URI actions;
///   other action types (JavaScript, Launch, GoToR, …) are removed, and a
///   link left without a destination/action is dropped.
/// - Not preserved: structure tree (/StructTreeRoot), article threads,
///   embedded-file/JavaScript name trees, optional-content properties,
///   page labels. Digital signatures are copied as form fields but are
///   invalidated by any page-level rewrite, as with every PDF editor.
/// </summary>
internal sealed class PdfStructurePreserver
{
    private const int MaxOutlineItems = 50_000;
    private const int MaxOutlineDepth = 32;
    private const int MaxFormFields = 50_000;
    private const int MaxNamedDests = 50_000;

    private readonly PdfObjectWriter _writer;
    private readonly List<(PdfDocumentReader Doc, PdfPageNode Page)> _selection;
    private readonly Dictionary<(PdfDocumentReader, int), int> _selectedPages = new();
    private readonly Dictionary<PdfDocumentReader, HashSet<int>> _allPages = new();
    private readonly List<PdfDocumentReader> _contributions = [];
    private readonly Dictionary<PdfDocumentReader, Dictionary<string, string?>> _destNames = new();
    private readonly List<(string Name, PdfValue Dest)> _namedDests = [];
    private readonly HashSet<int> _outputPageRefs;
    private readonly HashSet<object> _fixedActions = new(ReferenceEqualityComparer.Instance);
    private int? _outlinesRef;
    private PdfDict? _acroForm;

    public PdfStructurePreserver(PdfObjectWriter writer,
        List<(PdfDocumentReader Doc, PdfPageNode Page)> selection,
        IReadOnlyList<int> pageRefs)
    {
        _writer = writer;
        _selection = selection;
        for (int i = 0; i < selection.Count; i++)
        {
            var (doc, page) = selection[i];
            // First occurrence wins for link/outline targets.
            _selectedPages.TryAdd((doc, page.Ref.Number), pageRefs[i]);
            if (!_contributions.Contains(doc)) _contributions.Add(doc);
        }
        foreach (var doc in _contributions)
            _allPages[doc] = doc.Pages.Select(p => p.Ref.Number).ToHashSet();
        _outputPageRefs = pageRefs.ToHashSet();
        // A reference to a page that is not in the output must never copy
        // that page (and its content) into the result as an orphan object.
        _writer.RefInterceptor = (doc, number) =>
            _allPages.TryGetValue(doc, out var pages) && pages.Contains(number) &&
            !_selectedPages.ContainsKey((doc, number))
                ? new PdfNull()
                : null;
    }

    /// <summary>Copies named destinations, outlines and form fields. Call before copying pages.</summary>
    public void Prepare()
    {
        PrepareNamedDests();
        PrepareOutlines();
        PrepareAcroForm();
    }

    public void ApplyToCatalog(PdfDict catalog)
    {
        if (_namedDests.Count > 0)
        {
            var names = new List<PdfValue>();
            foreach (var (name, dest) in _namedDests.OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                names.Add(new PdfString(Encoding.Latin1.GetBytes(name), Hex: false));
                names.Add(dest);
            }
            catalog.Entries["Names"] = new PdfDict(new Dictionary<string, PdfValue>
            {
                ["Dests"] = new PdfDict(new Dictionary<string, PdfValue>
                {
                    ["Names"] = new PdfArray(names),
                }),
            });
        }
        if (_outlinesRef is { } outlines)
        {
            catalog.Entries["Outlines"] = new PdfRef(outlines, 0);
            catalog.Entries["PageMode"] = new PdfName("UseOutlines");
        }
        if (_acroForm is not null)
            catalog.Entries["AcroForm"] = _acroForm;
    }

    // ---- Named destinations ----

    private void PrepareNamedDests()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var doc in _contributions)
        {
            var map = new Dictionary<string, string?>(StringComparer.Ordinal);
            _destNames[doc] = map;
            foreach (var (name, destValue) in CollectNamedDests(doc))
            {
                if (map.ContainsKey(name)) continue;
                if (_namedDests.Count >= MaxNamedDests)
                    throw new PdfInputLimitException("manipulation.named-dests",
                        "MaxNamedDestinations", _namedDests.Count, MaxNamedDests);
                if (!IsValidDest(doc, destValue))
                {
                    map[name] = null; // dropped: references from this doc die too
                    continue;
                }
                string final = name;
                for (int suffix = 2; !used.Add(final); suffix++)
                    final = $"{name} ({suffix})";
                map[name] = final;
                _namedDests.Add((final, CopyDest(doc, destValue)));
            }
        }
    }

    private IEnumerable<(string Name, PdfValue Dest)> CollectNamedDests(PdfDocumentReader doc)
    {
        var results = new List<(string, PdfValue)>();
        var visited = new HashSet<int>();
        void WalkNameTree(PdfValue nodeValue, int depth)
        {
            if (depth > 16) return;
            if (nodeValue is PdfRef r && !visited.Add(r.Number)) return;
            if (doc.Resolve(nodeValue) is not PdfDict node) return;
            if (doc.Resolve(node.Get("Names") ?? new PdfNull()) is PdfArray names)
                for (int i = 0; i + 1 < names.Items.Count; i += 2)
                    if (doc.Resolve(names.Items[i]) is PdfString name)
                        results.Add((Encoding.Latin1.GetString(name.Bytes), names.Items[i + 1]));
            if (doc.Resolve(node.Get("Kids") ?? new PdfNull()) is PdfArray kids)
                foreach (var kid in kids.Items) WalkNameTree(kid, depth + 1);
        }
        if (doc.Resolve(doc.Catalog.Get("Names") ?? new PdfNull()) is PdfDict namesDict &&
            namesDict.Get("Dests") is { } destsTree)
            WalkNameTree(destsTree, 0);
        if (doc.Resolve(doc.Catalog.Get("Dests") ?? new PdfNull()) is PdfDict dests)
            foreach (var (name, dest) in dests.Entries)
                results.Add((name, dest));
        return results;
    }

    /// <summary>True when a destination (array, dict-with-/D, name or string) targets an output page.</summary>
    private bool IsValidDest(PdfDocumentReader doc, PdfValue destValue)
    {
        switch (doc.Resolve(destValue))
        {
            case PdfArray array:
                return array.Items.Count > 0 &&
                       array.Items[0] is PdfRef pageRef &&
                       _selectedPages.ContainsKey((doc, pageRef.Number));
            case PdfDict dict:
                return dict.Get("D") is { } inner && IsValidDest(doc, inner);
            case PdfName name:
                return ResolveDestName(doc, name.Value) is not null;
            case PdfString str:
                return ResolveDestName(doc, Encoding.Latin1.GetString(str.Bytes)) is not null;
            default:
                return false;
        }
    }

    private string? ResolveDestName(PdfDocumentReader doc, string name) =>
        _destNames.TryGetValue(doc, out var map) && map.TryGetValue(name, out var final)
            ? final
            : null;

    private PdfValue CopyDest(PdfDocumentReader doc, PdfValue destValue)
    {
        switch (doc.Resolve(destValue))
        {
            case PdfName name:
                return new PdfName(ResolveDestName(doc, name.Value) ?? name.Value);
            case PdfString str:
            {
                string name = Encoding.Latin1.GetString(str.Bytes);
                return new PdfString(
                    Encoding.Latin1.GetBytes(ResolveDestName(doc, name) ?? name), Hex: false);
            }
            case PdfDict dict when dict.Get("D") is { } inner &&
                                   doc.Resolve(inner) is PdfName or PdfString:
            {
                var copy = new PdfDict(new Dictionary<string, PdfValue>());
                foreach (var (k, v) in dict.Entries)
                    copy.Entries[k] = k == "D" ? CopyDest(doc, v) : _writer.CopyValue(doc, v);
                return copy;
            }
            default:
                return _writer.CopyValue(doc, destValue);
        }
    }

    // ---- Outlines ----

    private sealed class OutlineNode
    {
        public required PdfDocumentReader Doc;
        public required string Title;
        public PdfValue? Dest;
        public PdfValue? Action;
        public PdfValue? Color;
        public PdfValue? Flags;
        public bool Closed;
        public List<OutlineNode> Children = [];
    }

    private void PrepareOutlines()
    {
        var roots = new List<OutlineNode>();
        int total = 0;
        foreach (var doc in _contributions)
        {
            if (doc.Resolve(doc.Catalog.Get("Outlines") ?? new PdfNull()) is not PdfDict outlines)
                continue;
            var visited = new HashSet<int>();
            roots.AddRange(ParseOutlineLevel(doc, outlines.Get("First"), visited, 0, ref total));
        }
        roots = FilterOutlines(roots);
        if (roots.Count == 0) return;
        int rootRef = _writer.Reserve();
        var (first, last, visible) = BuildOutlineLevel(roots, rootRef);
        _writer.Set(rootRef, new PdfDict(new Dictionary<string, PdfValue>
        {
            ["Type"] = new PdfName("Outlines"),
            ["First"] = new PdfRef(first, 0),
            ["Last"] = new PdfRef(last, 0),
            ["Count"] = Num(visible),
        }));
        _outlinesRef = rootRef;
    }

    private List<OutlineNode> ParseOutlineLevel(PdfDocumentReader doc, PdfValue? firstValue,
        HashSet<int> visited, int depth, ref int total)
    {
        var nodes = new List<OutlineNode>();
        PdfValue? current = firstValue;
        while (current is not null && depth <= MaxOutlineDepth)
        {
            if (current is PdfRef r && !visited.Add(r.Number)) break;
            if (doc.Resolve(current) is not PdfDict item) break;
            if (++total > MaxOutlineItems)
                throw new PdfInputLimitException("manipulation.outlines",
                    "MaxOutlineItems", total, MaxOutlineItems);
            var node = new OutlineNode
            {
                Doc = doc,
                Title = doc.Resolve(item.Get("Title") ?? new PdfNull()) is PdfString title
                    ? PdfDocumentReader.DecodePdfTextString(title.Bytes)
                    : string.Empty,
                Dest = item.Get("Dest"),
                Action = item.Get("A"),
                Color = item.Get("C"),
                Flags = item.Get("F"),
                Closed = doc.Resolve(item.Get("Count") ?? new PdfNull()) is PdfNumber count &&
                         count.Value < 0,
            };
            if (item.Get("First") is { } firstChild)
                node.Children = ParseOutlineLevel(doc, firstChild, visited, depth + 1, ref total);
            nodes.Add(node);
            current = item.Get("Next");
        }
        return nodes;
    }

    private List<OutlineNode> FilterOutlines(List<OutlineNode> nodes)
    {
        var result = new List<OutlineNode>();
        foreach (var node in nodes)
        {
            node.Children = FilterOutlines(node.Children);
            bool hasTarget = node.Dest is not null || node.Action is not null;
            bool valid = (node.Dest is not null && IsValidDest(node.Doc, node.Dest)) ||
                         (node.Action is not null && IsValidAction(node.Doc, node.Action));
            if (!hasTarget || valid) result.Add(node);
            else result.AddRange(node.Children); // promote children of dropped items
        }
        return result;
    }

    private bool IsValidAction(PdfDocumentReader doc, PdfValue actionValue)
    {
        if (doc.Resolve(actionValue) is not PdfDict action) return false;
        return action.GetName("S") switch
        {
            "GoTo" => action.Get("D") is { } dest && IsValidDest(doc, dest),
            "URI" => doc.Resolve(action.Get("URI") ?? new PdfNull()) is PdfString,
            _ => false,
        };
    }

    private PdfValue CopyAction(PdfDocumentReader doc, PdfValue actionValue)
    {
        var action = (PdfDict)doc.Resolve(actionValue);
        var copy = new PdfDict(new Dictionary<string, PdfValue>());
        foreach (var (k, v) in action.Entries)
        {
            if (k == "Next") continue; // chained actions are not preserved
            copy.Entries[k] = k == "D" && action.GetName("S") == "GoTo"
                ? CopyDest(doc, v)
                : _writer.CopyValue(doc, v);
        }
        return copy;
    }

    private (int First, int Last, int Visible) BuildOutlineLevel(
        List<OutlineNode> nodes, int parentRef)
    {
        var refs = nodes.Select(_ => _writer.Reserve()).ToList();
        int visible = 0;
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var dict = new PdfDict(new Dictionary<string, PdfValue>
            {
                ["Title"] = new PdfString(EncodeTextString(node.Title), Hex: false),
                ["Parent"] = new PdfRef(parentRef, 0),
            });
            if (i > 0) dict.Entries["Prev"] = new PdfRef(refs[i - 1], 0);
            if (i + 1 < nodes.Count) dict.Entries["Next"] = new PdfRef(refs[i + 1], 0);
            if (node.Dest is not null && IsValidDest(node.Doc, node.Dest))
                dict.Entries["Dest"] = CopyDest(node.Doc, node.Dest);
            else if (node.Action is not null && IsValidAction(node.Doc, node.Action))
                dict.Entries["A"] = CopyAction(node.Doc, node.Action);
            if (node.Color is not null)
                dict.Entries["C"] = _writer.CopyValue(node.Doc, node.Color);
            if (node.Flags is not null)
                dict.Entries["F"] = _writer.CopyValue(node.Doc, node.Flags);
            visible++;
            if (node.Children.Count > 0)
            {
                var (first, last, childVisible) = BuildOutlineLevel(node.Children, refs[i]);
                dict.Entries["First"] = new PdfRef(first, 0);
                dict.Entries["Last"] = new PdfRef(last, 0);
                dict.Entries["Count"] = Num(node.Closed
                    ? -TotalDescendants(node)
                    : childVisible);
                if (!node.Closed) visible += childVisible;
            }
            _writer.Set(refs[i], dict);
        }
        return (refs[0], refs[^1], visible);
    }

    private static int TotalDescendants(OutlineNode node) =>
        node.Children.Sum(c => 1 + TotalDescendants(c));

    // ---- AcroForm ----

    private void PrepareAcroForm()
    {
        var fields = new List<PdfValue>();
        var usedRootNames = new HashSet<string>(StringComparer.Ordinal);
        PdfDict? firstForm = null;
        PdfDocumentReader? firstFormDoc = null;
        int sigFlags = 0;
        int fieldCount = 0;
        var seenRootFields = new HashSet<object>(ReferenceEqualityComparer.Instance);

        foreach (var doc in _contributions)
        {
            if (doc.Resolve(doc.Catalog.Get("AcroForm") ?? new PdfNull()) is not PdfDict form)
                continue;
            firstForm ??= form;
            firstFormDoc ??= doc;
            if (doc.Resolve(form.Get("SigFlags") ?? new PdfNull()) is PdfNumber sf)
                sigFlags |= (int)sf.Value;
            if (doc.Resolve(form.Get("Fields") ?? new PdfNull()) is not PdfArray rootFields)
                continue;
            foreach (var fieldValue in rootFields.Items)
            {
                var copied = _writer.CopyValue(doc, fieldValue);
                if (ResolveCopied(copied) is not PdfDict field) continue;
                if (!seenRootFields.Add(field)) continue;
                if (++fieldCount > MaxFormFields)
                    throw new PdfInputLimitException("manipulation.form-fields",
                        "MaxFormFields", fieldCount, MaxFormFields);
                // Merged field+widget whose page is not in the output: drop.
                if (field.GetName("Subtype") == "Widget" && field.Get("P") is PdfNull)
                    continue;
                PruneWidgets(field, new HashSet<int>(), ref fieldCount);
                RenameOnCollision(field, usedRootNames);
                fields.Add(copied);
            }
        }
        if (fields.Count == 0 || firstForm is null || firstFormDoc is null) return;

        _acroForm = new PdfDict(new Dictionary<string, PdfValue>
        {
            ["Fields"] = new PdfArray(fields),
        });
        foreach (string key in new[] { "DA", "DR", "Q", "NeedAppearances" })
            if (firstForm.Get(key) is { } value)
                _acroForm.Entries[key] = _writer.CopyValue(firstFormDoc, value);
        if (sigFlags != 0) _acroForm.Entries["SigFlags"] = Num(sigFlags);
        // /XFA intentionally dropped: XFA datasets would shadow merged fields.
    }

    private void PruneWidgets(PdfDict field, HashSet<int> visited, ref int fieldCount)
    {
        if (field.Get("Kids") is not { } kidsValue ||
            ResolveCopied(kidsValue) is not PdfArray kids) return;
        for (int i = kids.Items.Count - 1; i >= 0; i--)
        {
            if (kids.Items[i] is PdfRef r && !visited.Add(r.Number)) continue;
            if (ResolveCopied(kids.Items[i]) is not PdfDict kid) continue;
            if (kid.GetName("Subtype") == "Widget")
            {
                if (kid.Get("P") is PdfNull) kids.Items.RemoveAt(i);
            }
            else
            {
                if (++fieldCount > MaxFormFields)
                    throw new PdfInputLimitException("manipulation.form-fields",
                        "MaxFormFields", fieldCount, MaxFormFields);
                PruneWidgets(kid, visited, ref fieldCount);
            }
        }
        if (kids.Items.Count == 0) field.Entries.Remove("Kids");
    }

    private static void RenameOnCollision(PdfDict rootField, HashSet<string> usedRootNames)
    {
        if (rootField.Get("T") is not PdfString t) return;
        string name = PdfDocumentReader.DecodePdfTextString(t.Bytes);
        if (name.Length == 0) return;
        string final = name;
        for (int suffix = 2; !usedRootNames.Add(final); suffix++)
            final = $"{name} ({suffix})";
        if (final != name)
            rootField.Entries["T"] = new PdfString(EncodeTextString(final), Hex: false);
    }

    // ---- Link annotations on copied pages ----

    /// <summary>
    /// Fixes annotations of one copied page: /P points at the output page,
    /// link destinations are validated/renamed, unsupported actions removed.
    /// </summary>
    public void FixPageAnnots(PdfDocumentReader doc, PdfDict pageDict, int pageRef)
    {
        if (pageDict.Get("Annots") is not { } annotsValue ||
            ResolveCopied(annotsValue) is not PdfArray annots) return;
        for (int i = annots.Items.Count - 1; i >= 0; i--)
        {
            if (ResolveCopied(annots.Items[i]) is not PdfDict annot) continue;
            if (annot.Get("P") is PdfNull)
                annot.Entries["P"] = new PdfRef(pageRef, 0);
            if (annot.GetName("Subtype") != "Link") continue;

            bool hasDest = false;
            if (annot.Get("Dest") is { } dest)
            {
                if (TryFixDest(doc, dest, out var fixedDest))
                {
                    annot.Entries["Dest"] = fixedDest;
                    hasDest = true;
                }
                else annot.Entries.Remove("Dest");
            }
            bool hasAction = false;
            if (annot.Get("A") is { } actionValue &&
                ResolveCopied(actionValue) is PdfDict action)
            {
                if (!_fixedActions.Add(action))
                {
                    hasAction = true; // shared action dict already validated/rewritten
                }
                else
                {
                // The action dict in the output still carries source-form
                // destinations (named dests not yet renamed); validate
                // against the source document, then rewrite in place.
                string? kind = action.GetName("S");
                if (kind == "URI" && action.Get("URI") is { } uri &&
                    ResolveCopied(uri) is PdfString)
                {
                    hasAction = true;
                }
                else if (kind == "GoTo" && action.Get("D") is { } actionDest &&
                         TryFixDest(doc, actionDest, out var fixedActionDest))
                {
                    action.Entries["D"] = fixedActionDest;
                    action.Entries.Remove("Next");
                    hasAction = true;
                }
                if (!hasAction) annot.Entries.Remove("A");
                }
            }
            if (!hasDest && !hasAction)
                annots.Items.RemoveAt(i);
        }
        if (annots.Items.Count == 0) pageDict.Entries.Remove("Annots");
    }

    /// <summary>
    /// Validates a destination as copied into the output (page refs already
    /// remapped to output pages, excluded pages replaced by null) and
    /// rewrites named destinations through the rename map.
    /// </summary>
    private bool TryFixDest(PdfDocumentReader doc, PdfValue destValue, out PdfValue fixedDest)
    {
        fixedDest = destValue;
        switch (ResolveCopied(destValue))
        {
            case PdfArray array:
                return array.Items.Count > 0 &&
                       array.Items[0] is PdfRef pageRef &&
                       _outputPageRefs.Contains(pageRef.Number);
            case PdfDict dict when dict.Get("D") is { } inner:
                if (!TryFixDest(doc, inner, out var fixedInner)) return false;
                dict.Entries["D"] = fixedInner;
                return true;
            case PdfName name:
            {
                string? final = ResolveDestName(doc, name.Value);
                if (final is null) return false;
                fixedDest = new PdfName(final);
                return true;
            }
            case PdfString str:
            {
                string? final = ResolveDestName(doc, Encoding.Latin1.GetString(str.Bytes));
                if (final is null) return false;
                fixedDest = new PdfString(Encoding.Latin1.GetBytes(final), Hex: false);
                return true;
            }
            default:
                return false;
        }
    }

    private PdfValue? ResolveCopied(PdfValue value)
    {
        int guard = 0;
        while (value is PdfRef r)
        {
            if (++guard > 64 || !_writer.TryGet(r.Number, out var next)) return null;
            value = next;
        }
        return value;
    }

    private static PdfNumber Num(int value) =>
        new(value, value.ToString(CultureInfo.InvariantCulture));

    internal static byte[] EncodeTextString(string text)
    {
        if (text.All(c => c <= 0xFF)) return Encoding.Latin1.GetBytes(text);
        return [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)];
    }
}
