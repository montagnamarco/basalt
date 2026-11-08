using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Basalt.Workspace;

public sealed partial class RoslynLanguageService
{
    private static TextSpan? QuickActionReceiver(SyntaxToken? token, int position)
    {
        var member = token?.Parent?.FirstAncestorOrSelf<MemberAccessExpressionSyntax>();
        if (member is not null && member.SpanStart <= position && position <= member.Span.End)
            return member.Expression?.Span;

        // At the closing parenthesis the token belongs to the argument list,
        // not the member access. Keep the unresolved receiver's import available
        // after the user has finished writing the invocation.
        var invocation = token?.Parent?.FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (invocation?.Expression is MemberAccessExpressionSyntax invokedMember
            && invocation.SpanStart <= position && position <= invocation.Span.End)
        {
            return invokedMember.Expression?.Span;
        }

        return null;
    }
}
