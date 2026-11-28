using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Mdk.CommandLine.IngameScript.Pack.DefaultProcessors;

public partial class SymbolRenamer
{
    const string VarCandidateAnnotation = "MDK-var-candidate";

    /// <summary>
    ///     Shortens namespace-qualified local types: to <c>var</c> where that keeps the script's meaning, otherwise to the
    ///     type's keyword where it has one.
    /// </summary>
    static async Task<Document> ShortenLocalTypesAsync(Document document) => await UseKeywordTypesAsync(await UseImplicitTypesAsync(document));

    /// <summary>
    ///     Replaces namespace-qualified local types with <c>var</c> wherever <c>var</c> compiles and every expression in the
    ///     containing member still binds to the same members, operators and conversions. Each replacement is judged on the
    ///     script with all earlier replacements made, since one <c>var</c> can change what the next local infers.
    /// </summary>
    static async Task<Document> UseImplicitTypesAsync(Document document)
    {
        var root = await document.GetSyntaxRootAsync() ?? throw new InvalidOperationException("Failed to get syntax root.");
        var candidates = root.DescendantNodes().OfType<QualifiedNameSyntax>().Where(IsVarCandidate).ToArray();
        if (candidates.Length == 0)
            return document;
        var ids = candidates.Select((c, i) => (c, i)).ToDictionary(p => (SyntaxNode)p.c, p => p.i.ToString());
        root = root.ReplaceNodes(candidates, (original, n) => n.WithAdditionalAnnotations(new SyntaxAnnotation(VarCandidateAnnotation, ids[original])));
        document = document.WithSyntaxRoot(root);

        for (var i = 0; i < candidates.Length; i++)
        {
            var id = i.ToString();
            root = await document.GetSyntaxRootAsync() ?? throw new InvalidOperationException("Failed to get syntax root.");
            var model = await document.GetSemanticModelAsync() ?? throw new InvalidOperationException("Failed to get semantic model.");
            var type = (QualifiedNameSyntax)root.GetAnnotatedNodes(VarCandidateAnnotation).Single(n => n.GetAnnotations(VarCandidateAnnotation).Single().Data == id);
            var inferred = InferredType(model, type);
            if (inferred is null or { TypeKind: TypeKind.Error })
                continue;

            var varType = SyntaxFactory.IdentifierName("var").WithTriviaFrom(type).WithAdditionalAnnotations(type.GetAnnotations(VarCandidateAnnotation));
            if (type.ShouldBePreserved())
                varType = varType.WithAdditionalAnnotations(new SyntaxAnnotation("MDK", "preserve"));
            var trial = document.WithSyntaxRoot(root.ReplaceNode(type, varType));
            if (SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(type).Type, inferred))
            {
                document = trial;
                continue;
            }

            var trialRoot = await trial.GetSyntaxRootAsync() ?? throw new InvalidOperationException("Failed to get syntax root.");
            var trialModel = await trial.GetSemanticModelAsync() ?? throw new InvalidOperationException("Failed to get semantic model.");
            var trialVar = trialRoot.GetAnnotatedNodes(VarCandidateAnnotation).Single(n => n.GetAnnotations(VarCandidateAnnotation).Single().Data == id);
            if (KeepsMeaning(model, type, trialModel, trialVar))
                document = trial;
        }

        return document;
    }

    /// <summary>
    ///     A kept qualified local type that names a type with a C# keyword (System.Int32, System.Object) becomes the keyword:
    ///     the same type, written shorter.
    /// </summary>
    static async Task<Document> UseKeywordTypesAsync(Document document)
    {
        var root = await document.GetSyntaxRootAsync() ?? throw new InvalidOperationException("Failed to get syntax root.");
        var model = await document.GetSemanticModelAsync() ?? throw new InvalidOperationException("Failed to get semantic model.");
        var keywords = root.DescendantNodes().OfType<QualifiedNameSyntax>().Where(IsLocalType)
            .Select(type => (type, keyword: KeywordOf(model.GetTypeInfo(type).Type)))
            .Where(p => p.keyword != SyntaxKind.None)
            .ToDictionary(p => (SyntaxNode)p.type, p => p.keyword);
        if (keywords.Count == 0)
            return document;
        return document.WithSyntaxRoot(root.ReplaceNodes(keywords.Keys, (original, rewritten) =>
        {
            var keywordType = SyntaxFactory.PredefinedType(SyntaxFactory.Token(keywords[original])).WithTriviaFrom(rewritten);
            return original.ShouldBePreserved() ? keywordType.WithAdditionalAnnotations(new SyntaxAnnotation("MDK", "preserve")) : keywordType;
        }));
    }

    static SyntaxKind KeywordOf(ITypeSymbol? type) =>
        type?.SpecialType switch
        {
            SpecialType.System_Object => SyntaxKind.ObjectKeyword,
            SpecialType.System_String => SyntaxKind.StringKeyword,
            SpecialType.System_Boolean => SyntaxKind.BoolKeyword,
            SpecialType.System_Char => SyntaxKind.CharKeyword,
            SpecialType.System_SByte => SyntaxKind.SByteKeyword,
            SpecialType.System_Byte => SyntaxKind.ByteKeyword,
            SpecialType.System_Int16 => SyntaxKind.ShortKeyword,
            SpecialType.System_UInt16 => SyntaxKind.UShortKeyword,
            SpecialType.System_Int32 => SyntaxKind.IntKeyword,
            SpecialType.System_UInt32 => SyntaxKind.UIntKeyword,
            SpecialType.System_Int64 => SyntaxKind.LongKeyword,
            SpecialType.System_UInt64 => SyntaxKind.ULongKeyword,
            SpecialType.System_Single => SyntaxKind.FloatKeyword,
            SpecialType.System_Double => SyntaxKind.DoubleKeyword,
            SpecialType.System_Decimal => SyntaxKind.DecimalKeyword,
            _ => SyntaxKind.None
        };

    /// <summary>
    ///     The written type of a local: a local declaration, for, using or foreach variable.
    /// </summary>
    static bool IsLocalType(QualifiedNameSyntax node) =>
        node.Parent switch
        {
            ForEachStatementSyntax forEach => forEach.Type == node,
            VariableDeclarationSyntax declaration => declaration.Type == node && declaration.Parent is LocalDeclarationStatementSyntax or ForStatementSyntax or UsingStatementSyntax,
            _ => false
        };

    /// <summary>
    ///     A local type where <c>var</c> is allowed at all: one variable with an initializer and not a constant, or a
    ///     foreach variable.
    /// </summary>
    static bool IsVarCandidate(QualifiedNameSyntax node) =>
        IsLocalType(node) && (node.Parent is not VariableDeclarationSyntax declaration
                              || declaration is { Variables: [{ Initializer: not null }], Parent: not LocalDeclarationStatementSyntax { IsConst: true } });

    /// <summary>
    ///     The type <c>var</c> would infer. Null for initializers without a type of their own (null, lambdas, method groups).
    /// </summary>
    static ITypeSymbol? InferredType(SemanticModel model, QualifiedNameSyntax type) =>
        type.Parent switch
        {
            ForEachStatementSyntax forEach => model.GetForEachStatementInfo(forEach).ElementType,
            VariableDeclarationSyntax declaration => model.GetTypeInfo(declaration.Variables[0].Initializer!.Value).Type,
            _ => null
        };

    /// <summary>
    ///     Whether the member holding <paramref name="type" /> compiles with it replaced by <paramref name="trialVar" /> and
    ///     binds every node to the same symbol, or to an override or implementation of it, with no new boxing or other
    ///     user-defined conversion.
    /// </summary>
    static bool KeepsMeaning(SemanticModel model, QualifiedNameSyntax type, SemanticModel trialModel, SyntaxNode trialVar)
    {
        var member = type.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        var trialMember = trialVar.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        if (member == null || trialMember == null)
            return false;
        if (ErrorCount(trialModel, trialMember) > ErrorCount(model, member))
            return false;

        // The trees differ only in the replaced type, so outside it the nodes pair up in document order.
        var nodes = member.DescendantNodes(n => n != type).ToArray();
        var trialNodes = trialMember.DescendantNodes().ToArray();
        if (nodes.Length != trialNodes.Length)
            return false;
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            var trialNode = trialNodes[i];
            if (node == type)
                continue;
            if (node.RawKind != trialNode.RawKind)
                return false;
            // Another var takes whatever type its initializer now has; its uses are compared like everything else.
            if (node is IdentifierNameSyntax { IsVar: true } && node.Parent is VariableDeclarationSyntax or ForEachStatementSyntax)
                continue;
            var symbol = model.GetSymbolInfo(node).Symbol;
            var trialSymbol = trialModel.GetSymbolInfo(trialNode).Symbol;
            var exactReceiver = ExactReceiverType(trialModel, trialMember, trialNode);
            if (!IsSameOrDerived(symbol, trialSymbol, exactReceiver)
                && !IsSameTextFormatting(symbol, trialSymbol)
                && !IsSameBuiltInComparison(symbol, trialSymbol))
                return false;
            if (node is ExpressionSyntax expression && !IsSameConversion(model.GetConversion(expression), trialModel.GetConversion((ExpressionSyntax)trialNode), IsOnlyReadAsText(trialModel, (ExpressionSyntax)trialNode), exactReceiver))
                return false;
            if (node is CommonForEachStatementSyntax forEach)
            {
                var trialForEach = (CommonForEachStatementSyntax)trialNode;
                if (!IsSameForEach(model.GetForEachStatementInfo(forEach), trialModel.GetForEachStatementInfo(trialForEach), trialModel.GetTypeInfo(trialForEach.Expression).Type))
                    return false;
            }
            if (node is QueryClauseSyntax clause && !IsSameQueryClause(model.GetQueryClauseInfo(clause), trialModel.GetQueryClauseInfo((QueryClauseSyntax)trialNode)))
                return false;
        }

        return true;
    }

    static int ErrorCount(SemanticModel model, SyntaxNode node) => model.GetDiagnostics(node.Span).Count(d => d.Severity == DiagnosticSeverity.Error);

    static bool IsWrittenAfterDeclaration(SemanticModel model, SyntaxNode member, ISymbol local) =>
        member.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
            id.Parent switch
            {
                AssignmentExpressionSyntax assignment => assignment.Left == id,
                ArgumentSyntax argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None),
                PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax => id.Parent.IsKind(SyntaxKind.PreIncrementExpression) || id.Parent.IsKind(SyntaxKind.PreDecrementExpression)
                                                                               || id.Parent.IsKind(SyntaxKind.PostIncrementExpression) || id.Parent.IsKind(SyntaxKind.PostDecrementExpression),
                _ => false
            } && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, local));

    /// <summary>
    ///     The exact type of the object a member access, element access or call on <paramref name="node" /> goes to: a
    ///     sealed type or a value type, or the type a local was created with while it holds only that object. Null where a
    ///     subclass could be the object.
    /// </summary>
    static ITypeSymbol? ExactReceiverType(SemanticModel model, SyntaxNode member, SyntaxNode node)
    {
        var receiver = node switch
        {
            { Parent: MemberAccessExpressionSyntax access } when access.Name == node => access.Expression,
            { Parent: MemberBindingExpressionSyntax binding } when binding.Name == node => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            MemberAccessExpressionSyntax access => access.Expression,
            MemberBindingExpressionSyntax binding => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            ElementAccessExpressionSyntax element => element.Expression,
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } => access.Expression,
            InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax binding } => binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax access } => access.Expression,
            _ => null
        };
        if (receiver == null || model.GetTypeInfo(receiver).Type is not { } receiverType)
            return null;
        if (receiverType.IsValueType || receiverType.IsSealed)
            return receiverType;
        return receiver is IdentifierNameSyntax ? CreatedType(model, member, model.GetSymbolInfo(receiver).Symbol, 0) : null;
    }

    /// <summary>
    ///     The type of the object a local holds, where that is known: it is never written after its declaration, and its
    ///     initializer creates the object or is another such local.
    /// </summary>
    static ITypeSymbol? CreatedType(SemanticModel model, SyntaxNode member, ISymbol? local, int depth)
    {
        if (local is not ILocalSymbol || depth > 16 || IsWrittenAfterDeclaration(model, member, local))
            return null;
        var declarator = local.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<VariableDeclaratorSyntax>().FirstOrDefault();
        if (declarator == null || !member.Span.Contains(declarator.Span))
            return null;
        return declarator.Initializer?.Value switch
        {
            ObjectCreationExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax => model.GetTypeInfo(declarator.Initializer.Value).Type,
            IdentifierNameSyntax source => CreatedType(model, member, model.GetSymbolInfo(source).Symbol, depth + 1),
            _ => null
        };
    }

    /// <summary>
    ///     <c>Equals(object)</c> and <c>CompareTo(object)</c> against a built-in type's own <c>Equals(T)</c> and
    ///     <c>CompareTo(T)</c>: the framework implements each pair to give the same result.
    /// </summary>
    static bool IsSameBuiltInComparison(ISymbol? before, ISymbol? after) =>
        after is IMethodSymbol { Name: "Equals" or "CompareTo", Parameters: [var parameter] } afterMethod
        && afterMethod.ContainingType.SpecialType != SpecialType.System_Object
        && KeywordOf(afterMethod.ContainingType) != SyntaxKind.None
        && SymbolEqualityComparer.Default.Equals(parameter.Type, afterMethod.ContainingType)
        && before is IMethodSymbol { Parameters: [{ Type.SpecialType: SpecialType.System_Object }] } beforeMethod
        && beforeMethod.Name == afterMethod.Name;

    /// <summary>
    ///     A boxing conversion that was not there before boxes the value at each use instead of once, which changes
    ///     reference identity. That only matters where a reference to the box can be kept, so not where the value is
    ///     only turned into text. A method group conversion may name an override or implementation of the same method, as
    ///     a call may.
    /// </summary>
    static bool IsSameConversion(Conversion before, Conversion after, bool onlyReadAsText = false, ITypeSymbol? exactReceiver = null) =>
        (!after.IsBoxing || before.IsBoxing || onlyReadAsText)
        && (before.IsMethodGroup && after.IsMethodGroup ? IsSameOrDerived(before.MethodSymbol, after.MethodSymbol, exactReceiver) : IsSame(before.MethodSymbol, after.MethodSymbol));

    /// <summary>
    ///     Enumerating an array or a System.Collections.Generic type through its own enumerator yields the same items in
    ///     the same order as through <c>IEnumerable</c>; the framework's interface implementations call the public one.
    /// </summary>
    static bool IsSameForEach(ForEachStatementInfo before, ForEachStatementInfo after, ITypeSymbol? trialCollection) =>
        IsSameConversion(before.ElementConversion, after.ElementConversion)
        && (IsSameOrDerived(before.GetEnumeratorMethod, after.GetEnumeratorMethod)
            && IsSameOrDerived(before.MoveNextMethod, after.MoveNextMethod)
            && IsSameOrDerived(before.CurrentProperty, after.CurrentProperty)
            || before.GetEnumeratorMethod?.ContainingType.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T or SpecialType.System_Collections_IEnumerable
            && IsFrameworkCollection(trialCollection));

    static bool IsFrameworkCollection(ITypeSymbol? type) =>
        type switch
        {
            IArrayTypeSymbol => true,
            INamedTypeSymbol named => !named.Locations.Any(l => l.IsInSource) && named.ContainingNamespace.ToDisplayString() == "System.Collections.Generic",
            _ => false
        };

    /// <summary>
    ///     An argument of a method that only turns its arguments into text, an operand of string concatenation (also
    ///     <c>+=</c>), or an interpolation hole.
    /// </summary>
    static bool IsOnlyReadAsText(SemanticModel model, ExpressionSyntax expression) =>
        expression.Parent switch
        {
            ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } } => model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method && IsTextFormattingMethod(method),
            BinaryExpressionSyntax binary => IsStringConcatenation(model.GetSymbolInfo(binary).Symbol),
            AssignmentExpressionSyntax assignment => assignment.IsKind(SyntaxKind.AddAssignmentExpression) && assignment.Right == expression && IsStringConcatenation(model.GetSymbolInfo(assignment).Symbol),
            InterpolationSyntax => true,
            _ => false
        };

    /// <summary>
    ///     Two overloads of the same text formatting method, or two string concatenation operators: each turns every
    ///     argument into its <c>ToString()</c> text, so which overload binds does not change the result.
    /// </summary>
    static bool IsSameTextFormatting(ISymbol? before, ISymbol? after) =>
        IsStringConcatenation(before) && IsStringConcatenation(after)
        || before is IMethodSymbol beforeMethod && after is IMethodSymbol afterMethod
        && IsTextFormattingMethod(beforeMethod) && IsTextFormattingMethod(afterMethod)
        && beforeMethod.Name == afterMethod.Name && Identity(beforeMethod.ContainingType) == Identity(afterMethod.ContainingType);

    static bool IsStringConcatenation(ISymbol? symbol) =>
        symbol is IMethodSymbol { MethodKind: MethodKind.BuiltinOperator, Name: WellKnownMemberNames.AdditionOperatorName, ContainingType.SpecialType: SpecialType.System_String };

    /// <summary>
    ///     string.Concat and string.Format, and StringBuilder's Append, AppendFormat and Insert, limited to overloads whose
    ///     parameters are text, objects, scalars or a format provider. That leaves out char arrays and sequences, which
    ///     are not formatted with ToString.
    /// </summary>
    static bool IsTextFormattingMethod(IMethodSymbol method) =>
        !method.IsGenericMethod
        && method.Parameters.All(p => IsFormattedParameter(p.Type))
        && (method.ContainingType.SpecialType == SpecialType.System_String && method.Name is "Concat" or "Format"
            || method.ContainingType.ToDisplayString() == "System.Text.StringBuilder" && method.Name is "Append" or "AppendFormat" or "Insert");

    static bool IsFormattedParameter(ITypeSymbol type) =>
        type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object }
        || type.ToDisplayString() == "System.IFormatProvider"
        || type.SpecialType is SpecialType.System_Object or SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Char
            or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;

    static bool IsSameQueryClause(QueryClauseInfo before, QueryClauseInfo after) =>
        IsSameOrDerived(before.CastInfo.Symbol, after.CastInfo.Symbol) && IsSameOrDerived(before.OperationInfo.Symbol, after.OperationInfo.Symbol);

    /// <summary>
    ///     The same symbol, or one a call dispatches to anyway: an override of it, or, on an object of exactly
    ///     <paramref name="exactReceiver" />, the implementation of the interface member it is. A subclass can re-implement
    ///     an interface, so without the exact type an interface call and a class call can reach different methods. The two
    ///     symbols come from different compilations, so they are compared by identity string.
    /// </summary>
    static bool IsSameOrDerived(ISymbol? before, ISymbol? after, ITypeSymbol? exactReceiver = null)
    {
        if (IsSame(before, after))
            return true;
        if (before == null || after == null)
            return false;

        for (var overridden = Overridden(after); overridden != null; overridden = Overridden(overridden))
        {
            if (IsSame(before, overridden))
                return true;
        }

        if (before.ContainingType is { TypeKind: TypeKind.Interface } && exactReceiver != null)
        {
            var beforeId = Identity(before);
            foreach (var face in exactReceiver.AllInterfaces)
            {
                foreach (var interfaceMember in face.GetMembers(before.Name))
                {
                    if (Identity(interfaceMember) == beforeId && SymbolEqualityComparer.Default.Equals(exactReceiver.FindImplementationForInterfaceMember(interfaceMember), after))
                        return true;
                }
            }
        }

        return false;
    }

    static ISymbol? Overridden(ISymbol symbol) =>
        symbol switch
        {
            IMethodSymbol method => method.OverriddenMethod,
            IPropertySymbol property => property.OverriddenProperty,
            IEventSymbol @event => @event.OverriddenEvent,
            _ => null
        };

    static bool IsSame(ISymbol? before, ISymbol? after) =>
        before == null ? after == null : after != null && before.Kind == after.Kind && Identity(before) == Identity(after);

    static readonly SymbolDisplayFormat SignatureFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeRef)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut);

    /// <summary>
    ///     Locals, parameters and the like are told apart by name and declaring member; everything else by its documentation
    ///     id, which includes containing type, type arguments and parameter types. Built-in operators have an empty id, so
    ///     they fall back to their full signature.
    /// </summary>
    static string Identity(ISymbol symbol)
    {
        if (symbol is ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol)
            return symbol.Kind + ":" + symbol.Name + "@" + (symbol.ContainingSymbol == null ? "" : Identity(symbol.ContainingSymbol));
        var id = DocumentationCommentId.CreateReferenceId(symbol);
        return string.IsNullOrEmpty(id) ? symbol.Kind + ":" + symbol.ToDisplayString(SignatureFormat) : id;
    }
}
