using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

internal static class ArgumentNames
{
    internal static IEnumerable<string> Check(SemanticModel model)
    {
        foreach (var list in model.SyntaxTree.GetRoot().DescendantNodes().OfType<BaseArgumentListSyntax>())
        {
            if (list.Parent is null || model.GetOperation(list.Parent) is not { } call) continue;
            // Roslyn binds a parenthesized literal to its inner expression, not the ArgumentSyntax.
            foreach (var bound in call.ChildOperations.OfType<IArgumentOperation>())
            {
                if (bound is not { ArgumentKind: ArgumentKind.Explicit, Parameter: { } parameter } ||
                    bound.Syntax.FirstAncestorOrSelf<ArgumentSyntax>() is not { NameColon: null } argument || argument.Parent != list) continue;
                var assembly = parameter.ContainingAssembly.Name;
                if (assembly != "devtunnelsvc" && !assembly.StartsWith("DevTunnelSvc.", StringComparison.Ordinal)) continue;
                if (!NeedsName(parameter, argument.Expression)) continue;

                var location = argument.GetLocation().GetLineSpan();
                var start = location.StartLinePosition;
                yield return $"{location.Path}({start.Line + 1},{start.Character + 1}): error DTS003: Name this argument '{parameter.Name}:' to make its role explicit.";
            }
        }
    }

    private static bool NeedsName(IParameterSymbol parameter, ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax group) expression = group.Expression;
        if (expression is LiteralExpressionSyntax { Token.Value: bool })
            return parameter.Type.SpecialType == SpecialType.System_Boolean ||
                parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                    TypeArguments: [{ SpecialType: SpecialType.System_Boolean }] };

        if (!IsPort(parameter) || parameter.ContainingSymbol is not IMethodSymbol method ||
            !method.Parameters.Any(p => p.Ordinal != parameter.Ordinal && IsPort(p))) return false;
        var name = expression switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            _ => null
        };
        return !string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPort(IParameterSymbol p) =>
        p.Type.SpecialType == SpecialType.System_Int32 && (p.Name == "port" || p.Name.EndsWith("Port", StringComparison.Ordinal));
}
