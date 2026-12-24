namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Pure-managed font face collection replacing <c>SixLabors.Fonts.FontCollection</c>.
/// Stores parsed <see cref="TrueTypeFontFace"/> variants indexed by family name and style
/// (Regular, Bold, Italic, BoldItalic) with zero third-party dependencies.
/// </summary>
internal sealed class TrueTypeFontCollection
{
    private readonly Dictionary<string, StyleFamily> _families = new(StringComparer.OrdinalIgnoreCase);

    internal sealed class StyleFamily
    {
        public string Name { get; }
        private Lazy<TrueTypeFontFace?>? _regular, _bold, _italic, _boldItalic;

        public StyleFamily(string name) => Name = name;

        public void SetVariant(Lazy<TrueTypeFontFace?> face, bool bold, bool italic)
        {
            switch (bold, italic)
            {
                case (false, false): _regular ??= face; break;
                case (true, false):  _bold ??= face; break;
                case (false, true):  _italic ??= face; break;
                case (true, true):   _boldItalic ??= face; break;
            }
        }

        public TrueTypeFontFace? Resolve(bool bold, bool italic) => (bold, italic) switch
        {
            (true, true)   => _boldItalic?.Value ?? _bold?.Value ?? _italic?.Value ?? _regular?.Value,
            (true, false)  => _bold?.Value ?? _regular?.Value ?? _boldItalic?.Value ?? _italic?.Value,
            (false, true)  => _italic?.Value ?? _regular?.Value ?? _boldItalic?.Value ?? _bold?.Value,
            (false, false) => _regular?.Value ?? _bold?.Value ?? _italic?.Value ?? _boldItalic?.Value,
        };

        // Binding a resolved face must not materialize the other three styles.
        public (bool Bold, bool Italic) StyleOf(TrueTypeFontFace face)
        {
            if (_boldItalic is { IsValueCreated: true } && _boldItalic.Value == face)
                return (true, true);
            return (_bold is { IsValueCreated: true } && _bold.Value == face,
                    _italic is { IsValueCreated: true } && _italic.Value == face);
        }
    }

    internal StyleFamily? Add(ReadOnlyMemory<byte> fontBytes, string? explicitFamily = null, bool? explicitBold = null, bool? explicitItalic = null)
    {
        TrueTypeFontFace? face = TrueTypeFontFace.TryParse(fontBytes);
        if (face is null)
            return null;

        return AddFace(face, explicitFamily, explicitBold, explicitItalic);
    }

    internal StyleFamily AddFace(TrueTypeFontFace face, string? explicitFamily = null, bool? explicitBold = null, bool? explicitItalic = null)
    {
        bool bold = explicitBold ?? face.IsBold;
        bool italic = explicitItalic ?? face.IsItalic;

        string primaryName = !string.IsNullOrEmpty(explicitFamily) ? explicitFamily : face.FamilyName;
        StyleFamily family = GetOrCreate(primaryName);
        var resolved = new Lazy<TrueTypeFontFace?>(face);
        family.SetVariant(resolved, bold, italic);

        if (!string.IsNullOrEmpty(face.FamilyName) &&
            !string.Equals(face.FamilyName, primaryName, StringComparison.OrdinalIgnoreCase))
        {
            StyleFamily internalFamily = GetOrCreate(face.FamilyName);
            internalFamily.SetVariant(resolved, bold, italic);
        }

        return family;
    }

    internal void RegisterAlias(string alias, StyleFamily target)
    {
        if (!_families.ContainsKey(alias))
            _families[alias] = target;
    }

    internal bool TryGet(string familyName, [NotNullWhen(true)] out StyleFamily? family) =>
        _families.TryGetValue(familyName, out family);

    internal StyleFamily GetOrCreate(string name)
    {
        if (!_families.TryGetValue(name, out StyleFamily? family))
        {
            family = new StyleFamily(name);
            _families[name] = family;
        }
        return family;
    }
}
