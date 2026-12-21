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
        public TrueTypeFontFace? Regular { get; set; }
        public TrueTypeFontFace? Bold { get; set; }
        public TrueTypeFontFace? Italic { get; set; }
        public TrueTypeFontFace? BoldItalic { get; set; }

        public StyleFamily(string name) => Name = name;

        public void SetVariant(TrueTypeFontFace face, bool bold, bool italic)
        {
            switch (bold, italic)
            {
                case (false, false): Regular ??= face; break;
                case (true, false):  Bold ??= face; break;
                case (false, true):  Italic ??= face; break;
                case (true, true):   BoldItalic ??= face; break;
            }
        }

        public TrueTypeFontFace? Resolve(bool bold, bool italic) => (bold, italic) switch
        {
            (true, true)   => BoldItalic ?? Bold ?? Italic ?? Regular,
            (true, false)  => Bold ?? Regular ?? BoldItalic ?? Italic,
            (false, true)  => Italic ?? Regular ?? BoldItalic ?? Bold,
            (false, false) => Regular ?? Bold ?? Italic ?? BoldItalic,
        };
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
        family.SetVariant(face, bold, italic);

        if (!string.IsNullOrEmpty(face.FamilyName) &&
            !string.Equals(face.FamilyName, primaryName, StringComparison.OrdinalIgnoreCase))
        {
            StyleFamily internalFamily = GetOrCreate(face.FamilyName);
            internalFamily.SetVariant(face, bold, italic);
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

    private StyleFamily GetOrCreate(string name)
    {
        if (!_families.TryGetValue(name, out StyleFamily? family))
        {
            family = new StyleFamily(name);
            _families[name] = family;
        }
        return family;
    }
}
