using System;
using System.Collections.Generic;
using Ink.Runtime;
using Command = Ink.Runtime.ControlCommand.CommandType;

namespace inkdc
{
    public partial class StoryDecompiler
    {
        private static readonly Dictionary<Command, (string Name, int Arity)> ControlFunctions = new()
        {
            [Command.ChoiceCount] = ("CHOICE_COUNT", 0),
            [Command.Turns] = ("TURNS", 0),
            [Command.TurnsSince] = ("TURNS_SINCE", 1),
            [Command.ReadCount] = ("READ_COUNT", 1),
            [Command.Random] = ("RANDOM", 2),
            [Command.SeedRandom] = ("SEED_RANDOM", 1),
            [Command.ListRange] = ("LIST_RANGE", 3),
            [Command.ListRandom] = ("LIST_RANDOM", 1)
        };

        private static int FindMatchingEnd(Container container, int start, int end, Command open, Command close)
        {
            if (start >= end || !container.content[start].IsControlCommand(open))
                return -1;

            int depth = 1;
            for (int i = start + 1; i < end; i++)
            {
                if (container.content[i].IsControlCommand(open))
                    depth++;
                else if (container.content[i].IsControlCommand(close) && --depth == 0)
                    return i;
            }
            return -1;
        }

        private List<ICompiledStructure> AnalyzeEmbeddedExpression(Container container, ref int index, int limit)
        {
            int end = FindMatchingEnd(container, index, limit, Command.EvalStart, Command.EvalEnd);
            if (end < 0)
                throw ExpressionError(container, index, "Unclosed evaluation block");

            var statements = new List<ICompiledStructure>();
            var values = ReadExpressions(container, index + 1, end, statements);
            index = end + 1;

            // Globals can be assigned inside a shared block, while a statement-level assignment
            // consumes the result immediately after /ev.
            if (index < limit && container.content[index] is VariableAssignment assignment)
            {
                statements.Add(MakeAssignment(assignment, TakeValue(values)));
                index++;
            }
            if (values.Count != 0)
                throw ExpressionError(container, end, "Evaluation block left unconsumed values");

            return statements;
        }

        public Stack<ICompiledStructure> AnalyzeEvalBlock(Container container, ref int index)
        {
            int end = FindMatchingEnd(container, index, container.content.Count, Command.EvalStart, Command.EvalEnd);
            if (end <= index + 1)
                return null;

            var values = AnalyzeExpressionStack(container, index + 1, end, ignoreUnknown: true);
            if (values != null)
                index = end + 1;
            return values;
        }

        public ICompiledStructure AnalyzeExpression(Container container, int start, int end, bool ignoreUnknown = false)
        {
            var values = AnalyzeExpressionStack(container, start, end, ignoreUnknown);
            if (values?.Count == 1)
                return values.Pop();
            if (ignoreUnknown)
                return null;
            throw ExpressionError(container, start, "Expected exactly one expression value");
        }

        public Stack<ICompiledStructure> AnalyzeExpressionStack(Container container, int start, int end,
            bool ignoreUnknown = false)
        {
            try
            {
                return ReadExpressions(container, start, end, null);
            }
            catch (NotSupportedException) when (ignoreUnknown)
            {
                return null;
            }
        }

        private Stack<ICompiledStructure> ReadExpressions(Container container, int start, int end,
            List<ICompiledStructure> statements)
        {
            if (start < 0 || end < start || end > container.content.Count)
                throw ExpressionError(container, start, "Invalid evaluation bounds");

            var values = new Stack<ICompiledStructure>();
            for (int i = start; i < end; i++)
            {
                try
                {
                    switch (container.content[i])
                    {
                        case VariableReference reference:
                            values.Push(new CompiledVarRef(reference));
                            break;
                        case Value value:
                            values.Push(new CompiledValue(value));
                            break;
                        case Ink.Runtime.Void:
                            values.Push(new VoidExpression());
                            break;
                        case NativeFunctionCall call:
                            ReadNativeCall(values, call);
                            break;
                        case Divert divert when divert.isExternal || divert.pushesToStack:
                            ReadCall(values, divert);
                            break;
                        case VariableAssignment assignment when statements != null:
                            statements.Add(MakeAssignment(assignment, TakeValue(values)));
                            break;
                        case ControlCommand control:
                            i = ReadControl(container, i, end, control.commandType, values, statements);
                            break;
                        default:
                            throw new NotSupportedException($"Unsupported evaluation token {container.content[i]?.GetType().Name}");
                    }
                }
                catch (NotSupportedException error)
                {
                    throw ExpressionError(container, i, error.Message);
                }
            }
            return values;
        }

        private int ReadControl(Container container, int index, int end, Command command,
            Stack<ICompiledStructure> values, List<ICompiledStructure> statements)
        {
            if (ControlFunctions.TryGetValue(command, out var function))
            {
                BuildFunctionCall(values, function.Name, function.Arity);
                return index;
            }

            switch (command)
            {
                case Command.ListFromInt:
                    var argument = TakeValue(values);
                    if (TakeValue(values) is not CompiledValue { Value: StringValue name }
                        || Story.listDefinitions == null
                        || !Story.listDefinitions.TryListGetDefinition(name.value, out _))
                        throw new NotSupportedException("LIST conversion is missing its list definition");
                    values.Push(new FunctionCall(name.value, new() { argument }));
                    return index;

                case Command.PopEvaluatedValue when statements != null:
                    if (TakeValue(values) is not FunctionCall call)
                        throw new NotSupportedException("Cannot express a discarded non-call value as an Ink statement");
                    statements.Add(new StatementExpression(call));
                    return index;

                case Command.EvalOutput when statements != null:
                    statements.Add(new EmbeddedExpression(TakeValue(values)));
                    return index;

                case Command.BeginString:
                    int stringEnd = FindMatchingEnd(container, index, end, Command.BeginString, Command.EndString);
                    if (stringEnd < 0)
                        throw new NotSupportedException("Unclosed string expression");
                    values.Push(ReadQuotedString(container, index + 1, stringEnd));
                    return stringEnd;

                case Command.EvalStart:
                    int nestedEnd = FindMatchingEnd(container, index, end, Command.EvalStart, Command.EvalEnd);
                    if (nestedEnd < 0)
                        throw new NotSupportedException("Unclosed nested evaluation");
                    values.Push(AnalyzeExpression(container, index + 1, nestedEnd));
                    return nestedEnd;

                default:
                    throw new NotSupportedException($"Unsupported evaluation instruction {command}");
            }
        }

        private QuotedString ReadQuotedString(Container container, int start, int end)
        {
            var parts = new List<ICompiledStructure>();
            for (int i = start; i < end; i++)
            {
                if (container.content[i] is StringValue text)
                {
                    parts.Add(new QuotedText(text.value));
                    continue;
                }

                int evaluationEnd = FindMatchingEnd(container, i, end, Command.EvalStart, Command.EvalEnd);
                if (evaluationEnd <= i + 1
                    || !container.content[evaluationEnd - 1].IsControlCommand(Command.EvalOutput))
                    throw new NotSupportedException("Unsupported content in a string expression");

                parts.Add(new EmbeddedExpression(AnalyzeExpression(container, i + 1, evaluationEnd - 1)));
                i = evaluationEnd;
            }
            return new QuotedString(parts);
        }

        private void ReadNativeCall(Stack<ICompiledStructure> values, NativeFunctionCall call)
        {
            switch (call.name)
            {
                case "!":
                    values.Push(new UnaryExpression("not", TakeValue(values)));
                    break;
                case "_":
                    values.Push(new UnaryExpression("-", TakeValue(values)));
                    break;
                case var name when _binaryOperators.Contains(name):
                    BuildBinaryExpression(values, name);
                    break;
                case var name when name.Length > 0 && char.IsLetter(name[0]):
                    BuildFunctionCall(values, name, call.numberOfParameters);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported native operator '{call.name}'");
            }
        }

        private void ReadCall(Stack<ICompiledStructure> values, Divert divert)
        {
            if (divert.isExternal)
            {
                // External calls encode their own arity, even when no Ink fallback exists.
                BuildFunctionCall(values, divert.targetPathString, divert.externalArgs, external: true);
                RecordCallSignature((FunctionCall)values.Peek());
                return;
            }
            if (divert.hasVariableTarget)
                throw new NotSupportedException("Indirect function call has no encoded arity");

            var target = divert.targetPointer.container;
            if (target == null)
                throw new NotSupportedException("Unresolved Ink function target");
            BuildFunctionCall(values, FormatTargetPath(target.path), DetectArgCount(target));
            RecordCallSignature((FunctionCall)values.Peek());
        }

        private static VariableAssignmentExpression MakeAssignment(VariableAssignment assignment,
            ICompiledStructure initializer)
            => new(assignment.variableName, initializer, assignment.isGlobal, assignment.isNewDeclaration);

        private static ICompiledStructure TakeValue(Stack<ICompiledStructure> values)
        {
            if (!values.TryPop(out var value))
                throw new NotSupportedException("Evaluation stack is missing an operand");
            return value;
        }

        private static NotSupportedException ExpressionError(Container container, int index, string message)
            => new($"{message} (container '{container.path}', instruction {index})");
    }

    internal sealed class VoidExpression : ICompiledStructure
    {
        public void Decompile(StoryDecompiler dc)
            => throw new NotSupportedException("A void value cannot be emitted as an Ink expression");
    }

    internal sealed class QuotedString : ICompiledStructure
    {
        private readonly List<ICompiledStructure> parts;

        public QuotedString(List<ICompiledStructure> parts)
        {
            this.parts = parts;
        }

        public void Decompile(StoryDecompiler dc)
        {
            dc.Out("\"");
            foreach (var part in parts)
                part.Decompile(dc);
            dc.Out("\"");
        }
    }

    internal sealed class QuotedText : ICompiledStructure
    {
        private readonly string text;

        public QuotedText(string text)
        {
            this.text = text;
        }

        public void Decompile(StoryDecompiler dc)
        {
            if (text.Contains('\n') || text.Contains('\r'))
                throw new NotSupportedException("A quoted Ink string cannot contain a line break");
            foreach (char character in text)
            {
                if (character is '\\' or '"' or '{' or '}' or '<' or '>' or '#' or '|')
                    dc.Out("\\");
                dc.Out(character.ToString());
            }
        }
    }
}
