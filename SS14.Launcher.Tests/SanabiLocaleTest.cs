#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Linguini.Syntax.Ast;
using Linguini.Syntax.Parser;
using NUnit.Framework;

namespace SS14.Launcher.Tests;

/// <summary>
///     The two locales the fork maintains have the same strings, taking the same variables.
/// </summary>
[TestFixture]
public sealed class SanabiLocaleTest
{
    [Test]
    public void EnglishAndRussianHaveTheSameKeysAndVariables()
    {
        var english = ReadVariables("en-US");
        var russian = ReadVariables("ru");

        Assert.Multiple(() =>
        {
            Assert.That(russian.Keys, Is.EquivalentTo(english.Keys));
            foreach (var key in english.Keys.Intersect(russian.Keys))
                Assert.That(russian[key], Is.EquivalentTo(english[key]), key);
        });
    }

    /// <returns>The variables used by each message of the locale's sanabi.ftl.</returns>
    private static Dictionary<string, HashSet<string>> ReadVariables(string culture,
        [CallerFilePath] string thisFile = "")
    {
        // From the source tree: the launcher reads these as Avalonia assets, which tests can't load.
        var path = Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "SS14.Launcher", "Assets", "Locale",
            culture, "sanabi.ftl");
        using var reader = new StreamReader(path);
        var resource = new LinguiniParser(reader).Parse();
        Assert.That(resource.Errors, Is.Empty, path);

        return resource.Entries.OfType<AstMessage>().ToDictionary(
            message => message.Id.Name.ToString(),
            message => message.Attributes.Select(attribute => attribute.Value)
                .Append(message.Value)
                .SelectMany(Variables)
                .ToHashSet());
    }

    private static IEnumerable<string> Variables(Pattern? pattern)
        => pattern?.Elements.OfType<Placeable>().SelectMany(placeable => Variables(placeable.Expression)) ?? [];

    private static IEnumerable<string> Variables(IExpression expression) => expression switch
    {
        VariableReference variable => [variable.Id.Name.ToString()],
        Placeable placeable => Variables(placeable.Expression),
        SelectExpression select => Variables(select.Selector)
            .Concat(select.Variants.SelectMany(variant => Variables(variant.Value))),
        TextLiteral or NumberLiteral or MessageReference => [],
        // Not used by the fork's strings. Fail rather than miss a variable.
        _ => throw new NotSupportedException(expression.GetType().Name),
    };
}
