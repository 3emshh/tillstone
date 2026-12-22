using System.Reflection;
using System.Text.RegularExpressions;
using Acornima.Ast;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using BTCPayServer;
using BTCPayServer.Models.InvoicingModels;
using BTCPayServer.Plugins.Translations;
using Microsoft.AspNetCore.Mvc.Razor.Extensions;
using Microsoft.AspNetCore.Razor.Language;
using Microsoft.AspNetCore.Razor.Language.Intermediate;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json.Linq;
using Tillstone.Controllers;
using IElement = AngleSharp.Dom.IElement;
using INode = AngleSharp.Dom.INode;
using IText = AngleSharp.Dom.IText;

namespace Tillstone.Tests;

// Translates with a function. A text without a translation stays English, as in BTCPay.
internal sealed class TestLocalizer(Func<string, string?> translate) : IStringLocalizer
{
    public LocalizedString this[string name] => new(name, translate(name) ?? name);
    public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(translate(name) ?? name, arguments));
    public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];

    public static TestLocalizer For(string language)
    {
        var texts = TranslationTests.Load(language);
        return new TestLocalizer(texts.GetValueOrDefault);
    }
}

// The translations themselves, and whether the code uses them for every text that people see.
public partial class TranslationTests
{
    // These are the same in every language.
    private static readonly string[] Names = ["Stellar", "Memo", "ID", "G...", "(Circle)"];

    private static readonly string Source = Path.Combine(AppContext.BaseDirectory, "PluginSource");

    public static TheoryData<string> Languages => ["nl", "fr"];

    public static TheoryData<string> Views =>
        new(Directory.GetFiles(Source, "Stellar*.cshtml", SearchOption.AllDirectories).Select(f => Path.GetFileNameWithoutExtension(f)));

    internal static Dictionary<string, string> Load(string language)
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"Tillstone.Translations.{language}.json");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        return JObject.Parse(reader.ReadToEnd(), new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error })
            .Properties().ToDictionary(p => p.Name, p => p.Value.Value<string>()!);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryEnglishTextHasATranslationAndTheOtherWayRound(string language) =>
        Assert.Equal(EnglishTexts.All.Order(), Load(language).Keys.Order());

    [Theory]
    [MemberData(nameof(Languages))]
    public void NoTranslationIsEmpty(string language) =>
        Assert.DoesNotContain(Load(language), t => string.IsNullOrWhiteSpace(t.Value) || t.Value != t.Value.Trim());

    [Theory]
    [MemberData(nameof(Languages))]
    public void TranslationsKeepThePlaceholdersAndTheHtml(string language) =>
        Assert.All(Load(language), t =>
        {
            Assert.Equal(Parts(t.Key).Distinct(), Parts(t.Value).Distinct());
            // Throws on a loose brace. No text has more than three values.
            _ = string.Format(t.Value, "a", "b", "c");
        });

    private static IEnumerable<string> Parts(string text) => PlaceholderOrTag().Matches(text).Select(m => m.Value).Order();

    [GeneratedRegex(@"\{\d+\}|<[^>]*>")]
    private static partial Regex PlaceholderOrTag();

    [Fact]
    public void ExactlyTheTextsInTheCodeAreRegistered()
    {
        var used = Directory.GetFiles(Source, "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText)
            .Concat(Directory.GetFiles(Source, "Stellar*.cshtml", SearchOption.AllDirectories).Select(f => ReadView(f).Code))
            .SelectMany(code => TextsIn(CSharpSyntaxTree.ParseText(code).GetRoot()));

        Assert.Equal(EnglishTexts.All.Order(), used.Distinct().Order());
    }

    // What the code looks up, and the names of the fields of a form. ASP.NET looks those up.
    private static IEnumerable<string> TextsIn(SyntaxNode code) =>
        code.DescendantNodes().OfType<ElementAccessExpressionSyntax>().Where(IsLookup).Select(e => e.ArgumentList.Arguments[0].Expression)
            .Concat(code.DescendantNodes().OfType<AttributeSyntax>().Where(a => a.Name.ToString() == "Display").Select(a => a.ArgumentList!.Arguments.Single().Expression))
            .Select(e => Assert.IsType<LiteralExpressionSyntax>(e).Token.ValueText);

    private static bool IsLookup(ElementAccessExpressionSyntax access) => access.Expression.ToString().EndsWith("ocalizer");

    [Theory]
    [MemberData(nameof(Views))]
    public void AViewHasNoFixedText(string view)
    {
        var (code, page) = ReadView(Directory.GetFiles(Source, $"{view}.cshtml", SearchOption.AllDirectories).Single());

        Assert.Empty(FixedTextInHtml(page).Concat(FixedTextInScripts(page)).Concat(FixedTextInCode(code)).Except(Names));
    }

    private const string Value = "_value_";

    // The C# code that Razor makes of a view, and its HTML with _value_ for every value that the code writes.
    private static (string Code, IHtmlDocument Page) ReadView(string file)
    {
        var engine = RazorProjectEngine.Create(RazorConfiguration.Default, RazorProjectFileSystem.Create(Path.GetDirectoryName(file)!), RazorExtensions.Register);
        var document = engine.Process(engine.FileSystem.GetItem("/" + Path.GetFileName(file), FileKinds.Legacy));
        var html = new System.Text.StringBuilder();
        Write((IntermediateNode)document.Items[typeof(DocumentIntermediateNode)]!);
        return (document.GetCSharpDocument().GeneratedCode, new HtmlParser().ParseDocument(html.ToString()));

        void Write(IntermediateNode node)
        {
            switch (node)
            {
                case DirectiveIntermediateNode or CSharpCodeIntermediateNode:
                    break;
                case CSharpExpressionIntermediateNode or CSharpExpressionAttributeValueIntermediateNode or CSharpCodeAttributeValueIntermediateNode:
                    html.Append(Value);
                    break;
                case HtmlAttributeIntermediateNode attribute:
                    html.Append(attribute.Prefix);
                    WriteChildren(node);
                    html.Append(attribute.Suffix);
                    break;
                case HtmlAttributeValueIntermediateNode value:
                    html.Append(value.Prefix);
                    WriteChildren(node);
                    break;
                case IntermediateToken token:
                    html.Append(token.Content);
                    break;
                default:
                    WriteChildren(node);
                    break;
            }
        }

        void WriteChildren(IntermediateNode node)
        {
            foreach (var child in node.Children)
                Write(child);
        }
    }

    private static IEnumerable<INode> Nodes(INode node) =>
        node.ChildNodes.Concat(node is IHtmlTemplateElement template ? template.Content.ChildNodes : []).SelectMany(n => Nodes(n).Prepend(n));

    private static bool HasLetters(string? text) => text != null && text.Replace(Value, "").Any(char.IsLetter);

    private static IEnumerable<string> FixedTextInHtml(IHtmlDocument page)
    {
        foreach (var node in Nodes(page))
        {
            if (node is IText && node.Parent is not (IHtmlScriptElement or IHtmlStyleElement) && HasLetters(node.TextContent))
                yield return node.TextContent.Trim();
            foreach (var attribute in (node as IElement)?.Attributes.ToArray() ?? [])
            {
                if (attribute.Name is "aria-label" or "aria-description" or "placeholder" or "title" or "alt" && HasLetters(attribute.Value))
                    yield return attribute.Value;
                // Vue shows the outcome of these. Only the parts between ${ and } are not text.
                if (attribute.Name is "v-text" or "v-html" or ":title" or ":aria-label" or ":placeholder")
                    foreach (Match text in JavaScriptString().Matches(attribute.Value).Where(m => HasLetters(JavaScriptValue().Replace(m.Value, ""))))
                        yield return text.Value;
            }
        }
    }

    [GeneratedRegex("""'[^']*'|"[^"]*"|`[^`]*`""")]
    private static partial Regex JavaScriptString();

    [GeneratedRegex(@"\$\{[^}]*\}")]
    private static partial Regex JavaScriptValue();

    [GeneratedRegex(@"\p{L}\S*\s+\S*\p{L}")]
    private static partial Regex Words();

    private static IEnumerable<string> FixedTextInScripts(IHtmlDocument page) =>
        Nodes(page).OfType<IHtmlScriptElement>().Where(s => s.Text.Length > 0).SelectMany(s => FixedTextIn(new Acornima.Parser().ParseScript(s.Text)));

    // Strings with more than one word, and any string in a place that shows it. A value of the page has to come
    // from the serializer, so a string may not contain one either, except the address of the endpoints.
    private static IEnumerable<string> FixedTextIn(Node node)
    {
        foreach (var child in node.ChildNodes)
        {
            var text = child switch
            {
                Literal { Value: string value } => value,
                TemplateLiteral template => string.Concat(template.Quasis.Select(q => q.Value.Cooked)),
                _ => null
            };
            if (text != null && HasLetters(text) && (Words().IsMatch(text) || Shows(node, child)))
                yield return text;
            if (text != null && text.Contains(Value) && node is not VariableDeclarator { Id: Identifier { Name: "walletApiBase" } })
                yield return "not through the serializer: " + text;
            foreach (var found in FixedTextIn(child))
                yield return found;
        }
    }

    private static bool Shows(Node parent, Node text) => parent switch
    {
        NewExpression { Callee: Identifier { Name: "Error" } } => true,
        CallExpression { Callee: Identifier { Name: "show" or "alert" } } => true,
        LogicalExpression logical => logical.Right == text,
        ConditionalExpression conditional => conditional.Test != text && text is not Literal { Value: "text-danger" or "text-muted" }, // Bootstrap's colors
        AssignmentExpression { Left: MemberExpression { Property: Identifier { Name: "textContent" or "innerText" or "innerHTML" or "walletMessage" } } } => true,
        _ => false
    };

    // The same for the C# code of a view. BTCPay's tag helpers and the generated code itself have only single words.
    private static IEnumerable<string> FixedTextInCode(string code)
    {
        foreach (var node in CSharpSyntaxTree.ParseText(code).GetRoot().DescendantNodes())
        {
            var text = node switch
            {
                LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
                InterpolatedStringTextSyntax part => part.TextToken.ValueText.Trim(),
                _ => null
            };
            if (!HasLetters(text) || node.Ancestors().Any(a => a is AttributeListSyntax || a is ElementAccessExpressionSyntax access && IsLookup(access) ||
                    a is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "WriteLiteral" or "BeginWriteAttribute" or "WriteAttributeValue" } }))
                continue;
            var argument = node.Parent as ArgumentSyntax;
            var isFirst = (argument?.Parent as ArgumentListSyntax)?.Arguments[0] == argument;
            if (Words().IsMatch(text!) || node is InterpolatedStringTextSyntax || node.Parent is ConditionalExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression }
                || argument?.Parent?.Parent switch
                {
                    InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "Write" } } => true,
                    ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "LayoutModel" } } => !isFirst,
                    ImplicitObjectCreationExpressionSyntax => isFirst, // a breadcrumb
                    _ => false
                })
                yield return text!;
        }
    }

    // With quotes and everything else that could end a string or the script itself.
    private const string Awkward = " \"double\" 'single' `back` ${0} \\ </script> <!-- \u2028 \n é";

    [Fact]
    public async Task TheScriptsStayValidWithQuotesInATranslation()
    {
        // The few sentences with HTML of their own are not for scripts.
        var localizer = new TestLocalizer(text => text.Contains('<') ? text : text + Awkward);
        var refund = new StellarRefundViewModel { StoreId = "store", InvoiceId = "invoice", PaymentId = "1", Currency = "XLM", Paid = "10", Refundable = "10", CanRefund = true };

        foreach (var html in new[] { await ViewRenderer.Render("StellarCheckout", new CheckoutModel(), localizer), await ViewRenderer.Render("StellarRefund", refund, localizer) })
        {
            var script = Assert.Single(Nodes(new HtmlParser().ParseDocument(html)).OfType<IHtmlScriptElement>(), s => s.Text.Length > 0).Text;
            var texts = Assert.Single(new Acornima.Parser().ParseScript(script).DescendantNodes().OfType<VariableDeclarator>(), d => d.Id is Identifier { Name: "text" });
            var values = JObject.Parse(script[texts.Init!.Range.Start..texts.Init.Range.End]).PropertyValues().Select(v => v.Value<string>()!).ToList();
            Assert.True(values.Count >= 10);
            Assert.All(values, v => Assert.EndsWith(Awkward, v));
        }
    }
}
