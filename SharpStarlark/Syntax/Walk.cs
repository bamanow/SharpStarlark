using System;
using System.Collections.Generic;

namespace SharpStarlark.Syntax;

/// <summary>
/// Depth-first AST traversal utilities (ported from syntax/walk.go).
/// </summary>
public static class SyntaxWalker
{
    /// <summary>
    /// Traverses a syntax tree iteratively in depth-first order.
    /// Calls <paramref name="f"/>(n) on entry; if it returns true, visits
    /// each non-null child of <paramref name="n"/> and then calls <paramref name="f"/>(null) on exit.
    /// </summary>
    public static void Walk(Node n, Func<Node?, bool> f)
    {
        ArgumentNullException.ThrowIfNull(n);
        ArgumentNullException.ThrowIfNull(f);

        var stack = new Stack<Node?>(32);
        stack.Push(n);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur is null)
            {
                f(null);
                continue;
            }

            if (!f(cur))
                continue;

            // Push exit marker before children (pushed in reverse order so they pop left-to-right).
            stack.Push(null);

            switch (cur)
            {
                case FileNode file:
                    PushReverse(stack, file.Stmts);
                    break;

                case ExprStmt exprStmt:
                    stack.Push(exprStmt.X);
                    break;

                case BranchStmt:
                    break;

                case IfStmt ifStmt:
                    PushReverse(stack, ifStmt.False);
                    PushReverse(stack, ifStmt.True);
                    stack.Push(ifStmt.Cond);
                    break;

                case AssignStmt assignStmt:
                    stack.Push(assignStmt.RHS);
                    stack.Push(assignStmt.LHS);
                    break;

                case DefStmt defStmt:
                    PushReverse(stack, defStmt.Body);
                    PushReverse(stack, defStmt.Params);
                    stack.Push(defStmt.Name);
                    break;

                case ForStmt forStmt:
                    PushReverse(stack, forStmt.Body);
                    stack.Push(forStmt.X);
                    stack.Push(forStmt.Vars);
                    break;

                case WhileStmt whileStmt:
                    PushReverse(stack, whileStmt.Body);
                    stack.Push(whileStmt.Cond);
                    break;

                case ReturnStmt returnStmt:
                    if (returnStmt.Result is not null)
                        stack.Push(returnStmt.Result);
                    break;

                case LoadStmt loadStmt:
                    PushReverse(stack, loadStmt.To);
                    PushReverse(stack, loadStmt.From);
                    stack.Push(loadStmt.Module);
                    break;

                case Ident or Literal:
                    break;

                case ListExpr listExpr:
                    PushReverse(stack, listExpr.List);
                    break;

                case ParenExpr parenExpr:
                    stack.Push(parenExpr.X);
                    break;

                case CondExpr condExpr:
                    stack.Push(condExpr.False);
                    stack.Push(condExpr.True);
                    stack.Push(condExpr.Cond);
                    break;

                case IndexExpr indexExpr:
                    stack.Push(indexExpr.Y);
                    stack.Push(indexExpr.X);
                    break;

                case DictEntry dictEntry:
                    stack.Push(dictEntry.Value);
                    stack.Push(dictEntry.Key);
                    break;

                case SliceExpr sliceExpr:
                    if (sliceExpr.Step is not null)
                        stack.Push(sliceExpr.Step);
                    if (sliceExpr.Hi is not null)
                        stack.Push(sliceExpr.Hi);
                    if (sliceExpr.Lo is not null)
                        stack.Push(sliceExpr.Lo);
                    stack.Push(sliceExpr.X);
                    break;

                case Comprehension comp:
                    PushReverse(stack, comp.Clauses);
                    stack.Push(comp.Body);
                    break;

                case IfClause ifClause:
                    stack.Push(ifClause.Cond);
                    break;

                case ForClause forClause:
                    stack.Push(forClause.X);
                    stack.Push(forClause.Vars);
                    break;

                case TupleExpr tupleExpr:
                    PushReverse(stack, tupleExpr.List);
                    break;

                case DictExpr dictExpr:
                    PushReverse(stack, dictExpr.List);
                    break;

                case UnaryExpr unaryExpr:
                    if (unaryExpr.X is not null)
                        stack.Push(unaryExpr.X);
                    break;

                case BinaryExpr binaryExpr:
                    stack.Push(binaryExpr.Y);
                    stack.Push(binaryExpr.X);
                    break;

                case DotExpr dotExpr:
                    stack.Push(dotExpr.Name);
                    stack.Push(dotExpr.X);
                    break;

                case CallExpr callExpr:
                    PushReverse(stack, callExpr.Args);
                    stack.Push(callExpr.Fn);
                    break;

                case LambdaExpr lambdaExpr:
                    stack.Push(lambdaExpr.Body);
                    PushReverse(stack, lambdaExpr.Params);
                    break;

                default:
                    throw new InvalidOperationException($"Unexpected syntax node type: {cur.GetType()}");
            }
        }
    }

    private static void PushReverse<TNode>(Stack<Node?> stack, List<TNode>? nodes)
        where TNode : Node
    {
        if (nodes is null)
            return;

        for (var i = nodes.Count - 1; i >= 0; i--)
            stack.Push(nodes[i]);
    }
}