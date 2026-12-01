using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Traduzioni;

internal sealed record Candidato(string File, int Inizio, int Fine, int Riga, bool Interpolato, string Testo, bool Dubbio, string Contesto);

/// <summary>I testi nel codice C#: quali marcare con L.T / L.F e quali chiavi esistono già.</summary>
internal static class CodiceCSharp
{
    /// <summary>File con testi che la persona non vede (prove, strumenti da riga di comando, apparati finti).</summary>
    private static readonly string[] Saltati =
    {
        "Diagnostics/", "Localization/", "Sim/FakeLanRadio.cs", "Knob/KnobTool.cs", "Geo/WorldMap.cs",
    };

    public static IEnumerable<string> File(string radice) =>
        Directory.EnumerateFiles(Path.Combine(radice, "src"), "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal);

    private static string Relativo(string radice, string file) => Path.GetRelativePath(Path.Combine(radice, "src"), file).Replace('\\', '/');

    private static SyntaxTree Albero(string file) =>
        CSharpSyntaxTree.ParseText(System.IO.File.ReadAllText(file), new CSharpParseOptions(LanguageVersion.Preview));

    private static bool EConcatenazione(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax l => l.IsKind(SyntaxKind.StringLiteralExpression),
        BinaryExpressionSyntax b => b.IsKind(SyntaxKind.AddExpression) && EConcatenazione(b.Left) && EConcatenazione(b.Right),
        ParenthesizedExpressionSyntax p => EConcatenazione(p.Expression),
        _ => false,
    };

    private static string Valore(ExpressionSyntax e) => e switch
    {
        LiteralExpressionSyntax l => l.Token.ValueText,
        BinaryExpressionSyntax b => Valore(b.Left) + Valore(b.Right),
        ParenthesizedExpressionSyntax p => Valore(p.Expression),
        _ => "",
    };

    /// <summary>La stringa di formato come la crea il compilatore per FormattableString.</summary>
    private static string Formato(InterpolatedStringExpressionSyntax s)
    {
        var testo = new StringBuilder();
        var indice = 0;
        foreach (var parte in s.Contents)
        {
            if (parte is InterpolatedStringTextSyntax t)
                testo.Append(t.TextToken.ValueText.Replace("{{", "{").Replace("}}", "}").Replace("{", "{{").Replace("}", "}}"));
            else if (parte is InterpolationSyntax i)
            {
                testo.Append('{').Append(indice++);
                if (i.AlignmentClause != null) testo.Append(',').Append(i.AlignmentClause.Value.ToString());
                if (i.FormatClause != null) testo.Append(':').Append(i.FormatClause.FormatStringToken.ValueText);
                testo.Append('}');
            }
        }
        return testo.ToString();
    }

    private static string? NomeMetodo(InvocationExpressionSyntax i) => i.Expression switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
        IdentifierNameSyntax n => n.Identifier.ValueText,
        _ => null,
    };

    private static bool EChiamataL(InvocationExpressionSyntax i) =>
        i.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "L" } } m &&
        m.Name.Identifier.ValueText is "T" or "F" or "N";

    private static readonly HashSet<string> MetodiTecnici = new()
    {
        "Equals", "Contains", "StartsWith", "EndsWith", "IndexOf", "LastIndexOf", "Replace", "Split", "TrimStart", "TrimEnd",
        "Trim", "Join", "IsMatch", "Match", "Matches", "Combine", "ReadAllText", "WriteAllText", "AppendAllText", "ReadAllBytes",
        "GetFiles", "EnumerateFiles", "TryGetProperty", "GetProperty", "GetValueOrDefault", "ContainsKey", "TryGetValue",
        "Raise", "OnPropertyChanged", "FindResource", "TryFindResource", "SetResourceReference", "GetEnvironmentVariable",
        "Contains", "ToString", "ParseExact", "TryParseExact", "GetBytes", "Parse", "TryParse", "OpenSubKey", "GetValue",
        "Option", "SendCat", "Send", "Write", "Query", "Expect", "GetManifestResourceStream", "ParseAdd", "Format",
        "StartsWithSegments", "GetString", "Setting", "Number", "Later", "Free", "CatRequestAsync", "Exchange",
    };

    /// <summary>Perché un testo non va marcato qui, o null se si può.</summary>
    private static string? Escluso(ExpressionSyntax e)
    {
        for (SyntaxNode? n = e; n != null; n = n.Parent)
        {
            if (n is AttributeSyntax) return "attributo";
            if (n is InvocationExpressionSyntax gia && EChiamataL(gia)) return "già marcato";
        }
        var nodo = (SyntaxNode)e;
        while (nodo.Parent is ParenthesizedExpressionSyntax) nodo = nodo.Parent;
        var padre = nodo.Parent;
        if (padre is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax v } &&
            v.Parent?.Parent is FieldDeclarationSyntax f && f.Modifiers.Any(SyntaxKind.ConstKeyword)) return "const";
        if (padre is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax l } } &&
            l.Modifiers.Any(SyntaxKind.ConstKeyword)) return "const";
        if (padre is EqualsValueClauseSyntax { Parent: ParameterSyntax }) return "valore predefinito";
        if (padre is CaseSwitchLabelSyntax or ConstantPatternSyntax or RelationalPatternSyntax) return "confronto (case)";
        if (padre is BinaryExpressionSyntax b && (b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression)))
            return "confronto";
        if (padre is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax chiamata } } &&
            NomeMetodo(chiamata) is { } nome && MetodiTecnici.Contains(nome)) return "argomento di " + nome;
        if (padre is ArgumentSyntax { Parent: BracketedArgumentListSyntax }) return "chiave";
        if (padre is InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ComplexElementInitializerExpression } coppia &&
            coppia.Expressions.FirstOrDefault() == nodo) return "chiave";
        return null;
    }

    public static (List<Candidato> Candidati, List<Candidato> Esclusi) Analizza(string radice)
    {
        var candidati = new List<Candidato>();
        var esclusi = new List<Candidato>();
        foreach (var file in File(radice))
        {
            var relativo = Relativo(radice, file);
            if (Saltati.Any(s => relativo.StartsWith(s, StringComparison.Ordinal))) continue;
            var albero = Albero(file);
            var testoFile = albero.GetText();
            foreach (var nodo in albero.GetRoot().DescendantNodes().OfType<ExpressionSyntax>())
            {
                string testo;
                var interpolato = false;
                if (nodo is InterpolatedStringExpressionSyntax s)
                {
                    testo = Formato(s);
                    interpolato = true;
                }
                else if (EConcatenazione(nodo) && !(nodo.Parent is ExpressionSyntax p && EConcatenazione(p)) &&
                         nodo is not ParenthesizedExpressionSyntax)
                    testo = Valore(nodo);
                else continue;
                var esito = Testi.Valuta(testo, interpolato);
                if (esito == Testi.Esito.No) continue;
                var riga = testoFile.Lines.GetLinePosition(nodo.SpanStart).Line + 1;
                var contesto = testoFile.Lines[riga - 1].ToString().Trim();
                var motivo = Escluso(nodo);
                if (motivo == "già marcato") continue;
                var c = new Candidato(relativo, nodo.SpanStart, nodo.Span.End, riga, interpolato, testo, esito == Testi.Esito.Dubbio,
                    motivo ?? contesto);
                (motivo == null ? candidati : esclusi).Add(c);
            }
        }
        return (candidati, esclusi);
    }

    /// <summary>Marca i testi scelti e aggiunge «using DualRigControl.Localization;».</summary>
    public static int Avvolgi(string radice, IEnumerable<Candidato> scelti)
    {
        var totale = 0;
        foreach (var gruppo in scelti.GroupBy(c => c.File))
        {
            var file = Path.Combine(radice, "src", gruppo.Key);
            var byteOriginali = System.IO.File.ReadAllBytes(file);
            var bom = byteOriginali.Length >= 3 && byteOriginali[0] == 0xEF && byteOriginali[1] == 0xBB && byteOriginali[2] == 0xBF;
            var testo = System.IO.File.ReadAllText(file);
            var inserimenti = new List<(int Posizione, string Testo, int Ordine)>();
            foreach (var c in gruppo)
            {
                inserimenti.Add((c.Inizio, c.Interpolato ? "L.F(" : "L.T(", 0));
                inserimenti.Add((c.Fine, ")", 1));
                totale++;
            }
            var risultato = new StringBuilder(testo);
            foreach (var (posizione, aggiunta, _) in inserimenti.OrderByDescending(i => i.Posizione).ThenBy(i => i.Ordine))
                risultato.Insert(posizione, aggiunta);
            var finale = risultato.ToString();
            if (!finale.Contains("using DualRigControl.Localization;"))
            {
                var aCapo = finale.Contains("\r\n") ? "\r\n" : "\n";
                var radiceAlbero = CSharpSyntaxTree.ParseText(finale).GetCompilationUnitRoot();
                var ultimo = radiceAlbero.Usings.LastOrDefault();
                var posto = ultimo?.FullSpan.End ?? 0;
                finale = finale.Insert(posto, "using DualRigControl.Localization;" + aCapo + (ultimo == null ? aCapo : ""));
            }
            System.IO.File.WriteAllText(file, finale, new UTF8Encoding(bom));
        }
        return totale;
    }

    /// <summary>Le chiavi marcate: il testo italiano, come lo cercherà il programma.</summary>
    public static IEnumerable<(string Chiave, string Dove)> Chiavi(string radice)
    {
        foreach (var file in File(radice))
        {
            var relativo = Relativo(radice, file);
            if (relativo.StartsWith("Localization/", StringComparison.Ordinal)) continue;
            var albero = Albero(file);
            foreach (var chiamata in albero.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>().Where(EChiamataL))
            {
                var argomento = chiamata.ArgumentList.Arguments.FirstOrDefault()?.Expression;
                var riga = albero.GetText().Lines.GetLinePosition(chiamata.SpanStart).Line + 1;
                if (argomento is InterpolatedStringExpressionSyntax s) yield return (Formato(s), $"{relativo}:{riga}");
                else if (argomento != null && EConcatenazione(argomento)) yield return (Valore(argomento), $"{relativo}:{riga}");
            }
        }
    }
}
