using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace.Debugging;

/// <summary>A complete VB local assignment whose value cannot invoke code.</summary>
internal sealed record DebugLocalAssignment(string Name, string AdapterValue)
{
    internal static DebugLocalAssignment? Parse(string text)
    {
        var source = text.Trim();
        var statement = SyntaxFactory.ParseExecutableStatement(source, consumeFullText: true);
        if (statement.ContainsDiagnostics || statement.ContainsDirectives || statement.FullSpan.Length != source.Length)
            return null;

        if (statement is not AssignmentStatementSyntax assignment
            || !assignment.IsKind(SyntaxKind.SimpleAssignmentStatement)
            || assignment.Left is not IdentifierNameSyntax identifier
            || !IsSupportedLiteral(assignment.Right))
            return null;

        var values = VbExpressionTranslator.Candidates(assignment.Right.ToString());
        return values.Count == 1
            ? new DebugLocalAssignment(identifier.Identifier.ValueText, values[0])
            : null;
    }

    private static bool IsSupportedLiteral(ExpressionSyntax expression)
    {
        if (expression is LiteralExpressionSyntax literal)
        {
            return literal.IsKind(SyntaxKind.NothingLiteralExpression)
                || literal.Token.Value is string or char or bool
                || IsNumericLiteral(literal);
        }

        return expression is UnaryExpressionSyntax unary
            && unary.Kind() is SyntaxKind.UnaryMinusExpression or SyntaxKind.UnaryPlusExpression
            && unary.Operand is LiteralExpressionSyntax operand
            && IsNumericLiteral(operand);
    }

    private static bool IsNumericLiteral(LiteralExpressionSyntax literal) =>
        literal.Token.Value is byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal;
}
