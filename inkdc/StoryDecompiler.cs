using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Ink.Runtime;

namespace inkdc
{
    public partial class StoryDecompiler
    {
        public StoryDecompiler(Story story)
        {
            Story = story;
        }

        public Story Story { get; }
        private readonly StringBuilder result = new StringBuilder();
        private readonly Dictionary<string, int> externalParameters = new();
        private readonly HashSet<(Container Container, int Start, int End)> activeRanges = new();
        private bool inTagLine;
        private bool inQuotedString;
        public int ChoiceNesting { get; set; }
        public Dictionary<string, CallSignature> Signatures = new();

        public string DecompileRoot()
        {
            result.Clear();
            ChoiceNesting = 0;
            inTagLine = false;
            Signatures.Clear();
            externalParameters.Clear();
            Container mainContentContainer = Story.mainContentContainer;
            var namedContent = mainContentContainer.namedOnlyContent;
            var sections = new List<ICompiledStructure>();
            if (namedContent != null && namedContent.TryGetValue("global decl", out var global)
                && global is Container globals)
            {
                // The compiler closes global initialisation with an END, independently of the story.
                int end = globals.content.Count;
                if (end > 0 && globals.content[end - 1].IsControlCommand(ControlCommand.CommandType.End))
                    end--;
                sections.Add(AnalyzeContainer(globals, 0, end));
            }
            sections.Add(AnalyzeContainer(mainContentContainer));
            if (namedContent != null)
            {
                foreach (var (name, value) in namedContent)
                    if (name != "global decl" && value is Container namedContainer)
                        sections.Add(AnalyzeKnot(name, namedContainer));
            }
            // Parameter modes are encoded at call sites which can appear after a definition.
            foreach (var section in sections)
                section.Decompile(this);

            var declarations = new StringBuilder();
            foreach (var (name, arity) in externalParameters)
            {
                declarations.Append("EXTERNAL ").Append(name).Append('(');
                for (int i = 0; i < arity; i++)
                {
                    if (i != 0)
                        declarations.Append(", ");
                    declarations.Append("arg").Append(i + 1);
                }
                declarations.Append(")\n");
            }
            result.Insert(0, declarations.ToString());
            return result.ToString();
        }

        internal void RecordExternal(string name, int arity)
        {
            if (externalParameters.TryGetValue(name, out var existing) && existing != arity)
                throw new NotSupportedException($"Inconsistent argument counts for external '{name}'");
            externalParameters.TryAdd(name, arity);
        }

        internal void WriteParameterList(string name, IReadOnlyList<string> parameters)
        {
            if (parameters.Count == 0)
                return;

            Signatures.TryGetValue(name, out var signature);
            Out("(");
            for (int i = 0; i < parameters.Count; i++)
            {
                if (i > 0)
                    Out(", ");
                if (signature != null && i < signature.ParameterTypes.Length)
                {
                    if (signature.ParameterTypes[i] == ParameterType.Ref)
                        Out("ref ");
                    else if (signature.ParameterTypes[i] == ParameterType.Divert)
                        Out("-> ");
                }
                Out(parameters[i]);
            }
            Out(")");
        }

        internal string FormatTargetPath(Path target)
        {
            if (target == null || target.isRelative)
                throw new NotSupportedException("Cannot emit an unresolved divert target");

            // The runtime resolves a relative divert to its first instruction. Ink source
            // addresses that same location by the enclosing named knot or stitch.
            int end = target.length;
            while (end > 0 && target.GetComponent(end - 1).index == 0)
                end--;
            if (end == 0)
                throw new NotSupportedException($"Unnamed divert target '{target}'");

            var names = new string[end];
            for (int i = 0; i < end; i++)
            {
                var part = target.GetComponent(i);
                if (part.isIndex || part.isParent || part.name.Contains('-'))
                    throw new NotSupportedException($"Divert target '{target}' requires an Ink label");
                names[i] = part.name;
            }
            return string.Join(".", names);
        }

        internal string FormatDivertTarget(DivertTargetValue target)
        {
            var path = target.targetPath;
            if (path?.isRelative == true)
                path = target.ResolvePath(path).correctObj?.path;
            return FormatTargetPath(path);
        }

        internal bool TryWriteListDeclaration(string name, ICompiledStructure initializer)
        {
            if (initializer is not CompiledValue { Value: ListValue selected }
                || Story.listDefinitions == null
                || !Story.listDefinitions.TryListGetDefinition(name, out var definition))
                return false;

            if (selected.value.Any(item => !definition.items.TryGetValue(item.Key, out int number)
                                           || number != item.Value))
                throw new NotSupportedException($"Invalid starting items in list '{name}'");

            Out($"LIST {name} = ");
            bool first = true;
            long next = 1;
            foreach (var (item, number) in definition.items)
            {
                if (!first)
                    Out(", ");
                first = false;
                Out(selected.value.ContainsKey(item) ? $"({item.itemName})" : item.itemName);
                if (number != next)
                    Out($" = {number.ToString(CultureInfo.InvariantCulture)}");
                next = (long)number + 1;
            }
            Out("\n");
            return true;
        }

        internal bool IsGeneratedDone(Ink.Runtime.Object instruction)
        {
            var parent = instruction.parent as Container;
            return (parent == Story.mainContentContainer && ReferenceEquals(parent.content.LastOrDefault(), instruction))
                || (IsGeneratedGatherName(parent?.name) && parent.content.Count == 1 && parent.path.head?.isIndex == true);
        }

        private static bool IsGeneratedGatherName(string name)
            => name != null && name.StartsWith("g-", StringComparison.Ordinal)
               && name.Length > 2 && name.Skip(2).All(char.IsDigit);

        public void Out(string text)
        {
            if (inTagLine && text.Length != 0)
            {
                if (text[0] != '\n')
                    result.Append('\n');
                inTagLine = false;
            }
            result.Append(text);
        }

        internal void WriteTag(string text)
        {
            result.Append(inTagLine ? " # " : "# ").Append(text);
            inTagLine = true;
        }

        internal void WriteQuotedString(IEnumerable<ICompiledStructure> parts)
        {
            Out("\"");
            bool wasQuoted = inQuotedString;
            inQuotedString = true;
            try
            {
                foreach (var part in parts)
                    part.Decompile(this);
            }
            finally
            {
                inQuotedString = wasQuoted;
            }
            Out("\"");
        }

        internal void WriteText(string text)
        {
            if (!inQuotedString)
            {
                Out(text);
                return;
            }

            if (text.Contains('\n') || text.Contains('\r'))
                throw new NotSupportedException("A quoted Ink string cannot contain a line break");
            var escaped = new StringBuilder(text.Length);
            foreach (char character in text)
            {
                if (character is '\\' or '"' or '{' or '}' or '<' or '>' or '#' or '|')
                    escaped.Append('\\');
                escaped.Append(character);
            }
            Out(escaped.ToString());
        }

        public void EnsureNewLine()
        {
            if (result.Length > 0 && result[result.Length - 1] != '\n')
            {
                Out("\n");
            }
        }

        (List<string>, int) FindParameters(Container container)
        {
            List<string> parameters = new();
            int startIndex = 0;
            while (startIndex < container.content.Count &&
                container.content[startIndex] is VariableAssignment varAssign)
            {
                parameters.Insert(0, varAssign.variableName);
                startIndex++;
            }
            return (parameters, startIndex);
        }

        CompiledKnot AnalyzeKnot(string name, Container container)
        {
            (List<string> parameters, int startIndex) = FindParameters(container);
            

            //TODO surely there's a better way to do this, right?
            Predicate<Ink.Runtime.Object> popFunctionFinder = null;
            popFunctionFinder = c =>
            {
                if (c.IsControlCommand(ControlCommand.CommandType.PopFunction))
                {
                    return true;
                }
                else if (c is Container innerContainer)
                {
                    return innerContainer.content.Exists(popFunctionFinder) ||
                        System.Linq.Enumerable.ToList(innerContainer.namedContent.Values).Exists(
                            n => n is Ink.Runtime.Object namedObj && popFunctionFinder(namedObj)
                        );
                }
                else
                {
                    return false;
                }
            };
            bool isFunction = container.content.Exists(popFunctionFinder);

            CompiledContainer compiledContainer = AnalyzeContainer(container, startIndex);
            if (IsDivertToFirstStitch(compiledContainer, container))
            {
                compiledContainer.RemoveAt(0);
            }
            CompiledKnot knot = new CompiledKnot(name, compiledContainer, parameters, isFunction);

            if (container.namedOnlyContent != null)
            {
                foreach (string stitchName in container.namedOnlyContent.Keys)
                {
                    var namedContent = container.namedOnlyContent[stitchName];
                    if (namedContent is Container namedContainer)
                    {
                        (var stitchParameters, var stitchStartIndex) = FindParameters(namedContainer);
                        knot.Stitches.Add(new CompiledStitch(stitchName, $"{name}.{stitchName}",
                            AnalyzeContainer(namedContainer, stitchStartIndex), stitchParameters));
                    }
                }
            }
            return knot;
        }

        bool IsDivertToFirstStitch(CompiledContainer container, Container knot)
        {
            if (container.Count != 1 || container.At(0) is not DivertStatement divert
                || divert.HasVariableTarget || divert.IsThread || divert.IsTunnel || divert.Parameters.Length != 0)
                return false;

            var firstStitch = knot.namedOnlyContent?.Values.OfType<Container>().FirstOrDefault();
            if (firstStitch == null)
                return false;
            var target = Story.ContentAtPath(divert.TargetPath).correctObj;
            return ReferenceEquals(firstStitch, target)
                || (divert.TargetPath.lastComponent?.index == 0 && ReferenceEquals(firstStitch, target?.parent));
        }

        public CompiledContainer AnalyzeContainer(Container container, int index = 0, int endIndex = -1)
        {
            if (endIndex == -1)
                endIndex = container.content.Count;
            if (index < 0 || index > endIndex || endIndex > container.content.Count)
                throw new NotSupportedException($"Invalid content range in container '{container.path}'");
            var range = (container, index, endIndex);
            if (!activeRanges.Add(range))
                throw new NotSupportedException($"Recursive content reconstruction at '{container.path}'");
            try
            {
                return AnalyzeRange(container, index, endIndex);
            }
            finally
            {
                activeRanges.Remove(range);
            }
        }

        private CompiledContainer AnalyzeRange(Container container, int index, int endIndex)
        {
            List<ICompiledStructure> result = new();
            while (index < endIndex)
            {
                var weave = AnalyzeWeave(container, ref index);
                if (weave != null)
                {
                    result.Add(weave);
                    continue;
                }
                var multiConditional = AnalyzeMultilineConditional(container, ref index);
                if (multiConditional != null)
                {
                    result.Add(multiConditional);
                    continue;
                }
                if (container.content[index].IsControlCommand(ControlCommand.CommandType.EvalStart))
                {
                    var switchStatement = AnalyzeSwitch(container, ref index);
                    if (switchStatement != null)
                    {
                        result.Add(switchStatement);
                        continue;
                    }
                    var choice = AnalyzeChoice(container, ref index, endIndex);
                    if (choice != null)
                    {
                        result.Add(choice);
                        continue;
                    }
                    var sequence = AnalyzeSequence(container, ref index);
                    if (sequence != null)
                    {
                        result.Add(sequence);
                        continue;
                    }
                    var conditional = AnalyzeConditional(container, ref index);
                    if (conditional != null)
                    {
                        result.Add(conditional);
                        continue;
                    }
                    var divert = AnalyzeEvalBlockAndFollowingOperation(container, ref index, endIndex);
                    if (divert != null)
                    {
                        result.Add(divert);
                        continue;
                    }
                    var embedded = AnalyzeEmbeddedExpression(container, ref index, endIndex);
                    if (embedded != null)
                    {
                        result.AddRange(embedded);
                        continue;
                    }
                }
                if (container.content[index] is Container child)
                {
                    result.Add(AnalyzeContainer(child));
                }
                else if (container.content[index].IsControlCommand(ControlCommand.CommandType.StartThread))
                {
                    if (index + 1 < endIndex && container.content[index + 1] is Divert divert)
                    {
                        index++;
                        result.Add(new DivertStatement(divert.targetPath,
                            divert.pushesToStack && divert.stackPushType == PushPopType.Tunnel,
                            true, divert.variableDivertName, divert.hasVariableTarget));
                    }
                    else
                    {
                        throw new NotSupportedException("Start thread not followed by a divert");
                    }
                }
                else if (container.content[index] is Divert divert)
                {
                    result.Add(new DivertStatement(divert.targetPath,
                        divert.pushesToStack && divert.stackPushType == PushPopType.Tunnel,
                        false, divert.variableDivertName, divert.hasVariableTarget));
                }
                else
                {
                    result.Add(new CompiledObject(container.content[index]));
                }
                index++;
            }
            return new CompiledContainer(result);
        }

        ChoiceData AnalyzeChoice(Container container, ref int index, int endIndex = -1)
        {
            var content = container.content;
            if (endIndex < 0)
                endIndex = content.Count;
            if (index >= endIndex || !content[index].IsControlCommand(ControlCommand.CommandType.EvalStart))
            {
                return null;
            }
            int evalEnd = FindMatchingEnd(container, index, endIndex,
                ControlCommand.CommandType.EvalStart, ControlCommand.CommandType.EvalEnd);
            int choicePointIndex = evalEnd + 1;
            if (evalEnd < 0 || choicePointIndex >= endIndex || content[choicePointIndex] is not ChoicePoint choicePoint)
                return null;

            ChoiceData choiceData = new(choicePoint);
            ContainerCursor cursor = new(container, index + 1);

            if (choicePoint.hasStartContent)
            {
                if (!container.namedContent.TryGetValue("s", out var startContent)
                    || startContent is not Container startContentContainer)
                    throw new NotSupportedException($"Missing choice start content at {container.path}");
                // last element is divert to $r, need to skip it from decompilation
                choiceData.StartContent = AnalyzeContainer(startContentContainer, 0, startContentContainer.content.Count - 1);
                if (cursor.SkipToLabel("$r1"))
                {
                    cursor.SkipControlCommand(ControlCommand.CommandType.EndString);
                }
            }
            if (choicePoint.hasChoiceOnlyContent)
            {
                int startIndex = cursor.Index;
                int stringEnd = FindMatchingEnd(container, startIndex, evalEnd,
                    ControlCommand.CommandType.BeginString, ControlCommand.CommandType.EndString);
                if (stringEnd < 0)
                    throw new NotSupportedException($"Unclosed choice text at {container.path}");
                choiceData.ChoiceOnlyContent = AnalyzeContainer(container, startIndex + 1, stringEnd);
                cursor = new ContainerCursor(container, stringEnd + 1);
            }
            if (choicePoint.hasCondition)
            {
                choiceData.Condition = AnalyzeExpression(container, cursor.Index, evalEnd);
            }

            var target = Story.ContentAtPath(choicePoint.pathOnChoice).container;
            if (target != null)
            {
                ContainerCursor targetCursor = new(target);
                if (choicePoint.hasStartContent)
                {
                    targetCursor.SkipToLabel("$r2");
                }
                choiceData.InnerContent = AnalyzeContainer(target, targetCursor.Index);
            }
            else
            {
                throw new NotSupportedException($"Missing choice target {choicePoint.pathOnChoice}");
            }

            index = choicePointIndex + 1;
            return choiceData;
        }

        WeaveData AnalyzeWeave(Container container, ref int index)
        {
            List<ChoiceData> choices = new();
            int localIndex = index;
            while (true)
            {
                if (localIndex < container.content.Count &&
                    container.content [localIndex] is Container childContainer)
                {
                    var childIndex = 0;
                    ChoiceData choice = AnalyzeChoice(childContainer, ref childIndex);
                    if (choice == null || childIndex < childContainer.content.Count - 1) break;
                    choices.Add(choice);
                    localIndex++;
                }
                else
                {
                    break;
                }
            }
            if (choices.Count == 0) return null;

            Path maybeGatherPath = ExtractGatherPath(choices [0]);
            if (maybeGatherPath != null)
            {
                for (int i = 1; i < choices.Count; i++)
                {
                    Path otherPath = ExtractGatherPath(choices[i]);
                    if (otherPath == null || maybeGatherPath.componentsString != otherPath.componentsString)
                    {
                        maybeGatherPath = null;
                        break;
                    }
                }
            }
            CompiledContainer gatherContent = null;
            Path outerGatherPath = null;
            if (maybeGatherPath != null)
            {
                SearchResult searchResult = Story.ContentAtPath(maybeGatherPath);
                var gatherContainer = searchResult.container ?? searchResult.correctObj?.parent as Container;
                // Compiled weaves use anonymous gather names. A shared divert to a different
                // knot is ordinary source code and must not be pulled into the weave.
                if (searchResult.correctObj != null && IsGeneratedGatherName(gatherContainer?.name))
                {
                    foreach (var choice in choices)
                    {
                        if (choice.InnerContent.Last() is DivertStatement)
                        {
                            choice.InnerContent.RemoveAt(choice.InnerContent.Count - 1);
                        }
                        else 
                        {
                            var weave = LastWeaveForChoice(choice);
                            if (weave != null)
                            {
                                weave.GatherContent = null;
                            }
                        }
                    }
                    var gatherIndex = searchResult.container != null ? 0 : maybeGatherPath.lastComponent.index;
                    gatherContent = AnalyzeContainer(gatherContainer, gatherIndex);
                    outerGatherPath = maybeGatherPath;
                }
            }
            index = localIndex;
            return new WeaveData(choices, gatherContent, outerGatherPath);
        }

        Path ExtractGatherPath(ChoiceData choice)
        {
            if (choice.InnerContent == null || choice.InnerContent.Count == 0) return null;
            if (choice.InnerContent.Last() is DivertStatement divert)
            {
                return divert.TargetPath;
            }
            WeaveData weaveData = LastWeaveForChoice(choice);
            if (weaveData != null)
            {
                return weaveData.OuterGatherPath;
            }

            return null;
        }

        WeaveData LastWeaveForChoice(ChoiceData choice)
        {
            if (choice.InnerContent?.Last() is CompiledContainer container &&
                container.Last() is WeaveData weaveData)
            {
                while (weaveData.GatherContent?.Last() is WeaveData nextWeaveData)
                {
                    weaveData = nextWeaveData;
                }
                return weaveData;
            }
            return null;
        }

        SequenceData AnalyzeSequence(Container container, ref int index)
        {
            var cursor = new ContainerCursor(container, index);
            if (!cursor.SkipControlCommand(ControlCommand.CommandType.EvalStart)
                || !cursor.SkipControlCommand(ControlCommand.CommandType.VisitIndex))
                return null;

            var cycle = false;
            var shuffle = false;
            if (cursor.Current is IntValue)
            {
                cursor.TakeNext();
            }
            if (cursor.Current is NativeFunctionCall functionCall && functionCall.name == "%")
            {
                cycle = true;
            }
            else if (cursor.Current.IsControlCommand(ControlCommand.CommandType.SequenceShuffleIndex))
            {
                shuffle = true;
            }
            var branches = new List<CompiledContainer>();
            while (!cursor.AtEnd() && !cursor.Current.IsControlCommand(ControlCommand.CommandType.NoOp))
            {
                if (cursor.Current is Divert divert && IsSequenceBranchDivert(divert))
                {
                    var branchContainer = divert.targetPointer.container;
                    if (branchContainer != null)
                    {
                        // first element is a PopGeneratedValue(), last is divert back
                        branches.Add(AnalyzeContainer(branchContainer, 1, branchContainer.content.Count - 1));
                    }
                }
                cursor.TakeNext();
            }
            if (cursor.AtEnd())
            {
                return null;
            }
            cursor.SkipControlCommand(ControlCommand.CommandType.NoOp);
            index = cursor.Index;
            return new SequenceData(branches, cycle, shuffle);
        }

        private static bool IsSequenceBranchDivert(Divert divert)
        {
            Pointer targetPointer = divert.targetPointer;
            if (targetPointer.container == null) return false;
            var name = targetPointer.container.name;
            return name != null && name.StartsWith("s") && targetPointer.index == 0;
        }

        ConditionalData AnalyzeConditional(Container container, ref int index)
        {
            var cursor = new ContainerCursor(container, index);
            cursor.SkipControlCommand(ControlCommand.CommandType.EvalStart);
            int conditionStart = cursor.Index;
            if (!cursor.SkipToMatchingEvalEnd())
            {
                return null;
            }
            int conditionEnd = cursor.Index - 1;
            List<CompiledContainer> branches = new();
            while (cursor.Current is Container nestedContainer)
            {
                if (nestedContainer.content.FirstOrDefault() is Divert divert)
                {
                    var branchContainer = divert.targetPointer.container;
                    if (branchContainer == null || branchContainer.content.Count == 0)
                        return null;
                    // last element is divert to rejoin target
                    branches.Add(AnalyzeContainer(branchContainer, 0, branchContainer.content.Count - 1));
                }
                else
                {
                    return null;
                }
                cursor.TakeNext();
            }
            if (cursor.Current.IsControlCommand(ControlCommand.CommandType.NoOp))
            {
                cursor.TakeNext();
                index = cursor.Index;
                return new ConditionalData(new() { AnalyzeExpression(container, conditionStart, conditionEnd) },
                    branches);
            }

            return null;
        }

        ConditionalData AnalyzeMultilineConditional(Container container, ref int index, ICompiledStructure discriminator = null)
        {
            var branches = new List<CompiledContainer>();
            var conditions = new List<ICompiledStructure>();
            int nextIndex = index;
            for (int curIndex = index;
                curIndex < container.content.Count && container.content[curIndex] is Container child;
                curIndex++)
            {
                var childCursor = new ContainerCursor(child);
                if (discriminator != null && !(childCursor.Current is Divert))
                {
                    if (childCursor.Current.IsControlCommand(ControlCommand.CommandType.Duplicate))
                    {
                        childCursor.TakeNext();
                    }
                    else
                    {
                        return null;
                    }
                }
                if (childCursor.Current.IsControlCommand(ControlCommand.CommandType.EvalStart))
                {
                    childCursor.TakeNext();
                    int conditionStart = childCursor.Index;
                    if (!childCursor.SkipToMatchingEvalEnd())
                    {
                        return null;
                    }
                    if (childCursor.Current is Divert divert && divert.isConditional)
                    {
                        int conditionEnd = childCursor.Index - 1;
                        if (discriminator != null)
                        {
                            // skip == operation which compares against value pushed by Duplicate
                            conditionEnd--;
                        }
                        conditions.Add(AnalyzeExpression(child, conditionStart, conditionEnd));
                        var branchContainer = divert.targetPointer.container;
                        // last element is divert to rejoin target; first element is 'pop' if discriminator is specified
                        branches.Add(AnalyzeContainer(branchContainer, discriminator != null ? 1 : 0, branchContainer.content.Count - 1));
                        nextIndex = curIndex + 1;
                    }
                    else
                    {
                        return null;
                    }
                }
                else if (childCursor.Current is Divert divert && !divert.isConditional && branches.Count > 0)
                {
                    var branchContainer = divert.targetPointer.container;
                    // last element is divert to rejoin target; first element is 'pop' if discriminator is specified
                    branches.Add(AnalyzeContainer(branchContainer, discriminator != null ? 1 : 0, branchContainer.content.Count - 1));
                    nextIndex = curIndex + 1;
                    break;
                }
                else
                {
                    return null;
                }
            }

            if (branches.Count > 0)
            {
                if (discriminator != null && branches.Count == conditions.Count
                    && nextIndex < container.content.Count
                    && container.content[nextIndex].IsControlCommand(ControlCommand.CommandType.PopEvaluatedValue))
                {
                    // A switch without an else branch discards the unmatched discriminator.
                    nextIndex++;
                }
                if (nextIndex < container.content.Count &&
                    container.content[nextIndex].IsControlCommand(ControlCommand.CommandType.NoOp))
                {
                    nextIndex++;
                }
                index = nextIndex;
                return new ConditionalData(conditions, branches, discriminator);
            }
            return null;
        }

        ConditionalData AnalyzeSwitch(Container container, ref int index)
        {
            var endIndex = index;
            Stack<ICompiledStructure> stack = AnalyzeEvalBlock(container, ref endIndex);
            if (stack == null || stack.Count != 1) return null;
            var conditional = AnalyzeMultilineConditional(container, ref endIndex, stack.Pop());
            if (conditional != null)
            {
                index = endIndex;
            }
            return conditional;
        }

        ICompiledStructure AnalyzeEvalBlockAndFollowingOperation(Container container, ref int index, int limit)
        {
            var endIndex = index;
            Stack<ICompiledStructure> stack = AnalyzeEvalBlock(container, ref endIndex, limit);
            if (stack == null || endIndex >= limit) return null;
            if (container.content[endIndex].IsControlCommand(ControlCommand.CommandType.PopTunnel))
            {
                index = endIndex + 1;
                var destination = TakeValue(stack);
                if (destination is VoidExpression && stack.Count == 0)
                    return new TunnelOnwardsStatement(null, Array.Empty<ICompiledStructure>());
                if (destination is CompiledValue { Value: DivertTargetValue target })
                    return new TunnelOnwardsStatement(target, stack.Reverse().ToArray());
                throw ExpressionError(container, endIndex, "Invalid tunnel return destination");
            }
            if (stack.Count == 0) return null;

            // The forked thread enters the target with these already-evaluated arguments.
            bool isThread = container.content[endIndex].IsControlCommand(ControlCommand.CommandType.StartThread);
            int divertIndex = isThread ? endIndex + 1 : endIndex;
            if (divertIndex < limit && container.content[divertIndex] is Divert divert
                && !divert.isConditional && !divert.isExternal)
            {
                if (!divert.hasVariableTarget && divert.targetPointer.container is Container { hasValidName: true } target)
                    RecordSignature(FormatTargetPath(target.path), stack.Reverse(), isExternal: false, isFunction: false);
                index = divertIndex + 1;
                return new DivertStatement(divert.targetPath,
                    divert.pushesToStack && divert.stackPushType == PushPopType.Tunnel,
                    isThread, divert.variableDivertName, divert.hasVariableTarget,
                    stack);
            }
            if (container.content[endIndex].IsControlCommand(ControlCommand.CommandType.PopFunction))
            {
                index = endIndex + 1;
                return new StatementExpression(new ReturnStatement(stack.Pop()));
            }
            return null;
        }

        int DetectArgCount(Container container)
        {
            for (int i = 0; i < container.content.Count; i++)
            {
                if (!(container.content [i] is VariableAssignment))
                {
                    return i;
                }
            }
            return container.content.Count;
        }

        void RecordCallSignature(FunctionCall call)
            => RecordSignature(call.Name, call.Operands, call.IsExternal, isFunction: true);

        private static ParameterType GetParameterType(ICompiledStructure argument)
        {
            return argument switch
            {
                CompiledValue { Value: DivertTargetValue } => ParameterType.Divert,
                CompiledValue { Value: VariablePointerValue } => ParameterType.Ref,
                _ => ParameterType.Regular
            };
        }

        private void RecordSignature(string name, IEnumerable<ICompiledStructure> arguments, bool isExternal,
            bool isFunction)
        {
            var operands = arguments.ToArray();
            var modes = operands.Select(GetParameterType).ToArray();
            var valueArguments = operands.Select(argument => argument is QuotedString
                or CompiledValue { Value: not (DivertTargetValue or VariablePointerValue) }).ToArray();
            if (Signatures.TryGetValue(name, out var previous) && previous.ParameterTypes.Length == modes.Length)
            {
                for (int i = 0; i < modes.Length; i++)
                {
                    if (modes[i] == ParameterType.Regular || previous.ParameterTypes[i] == ParameterType.Ref)
                        modes[i] = previous.ParameterTypes[i];
                    valueArguments[i] |= previous.ValueArguments[i];
                }
                isExternal |= previous.IsExternal;
                isFunction |= previous.IsFunction;
            }
            // A plain parameter can receive a divert target as a value. A caller passing a
            // regular literal to the same parameter rules out the narrower -> annotation.
            for (int i = 0; i < modes.Length; i++)
                if (modes[i] == ParameterType.Divert && valueArguments[i])
                    modes[i] = ParameterType.Regular;
            Signatures[name] = new CallSignature(modes, valueArguments, isExternal, isFunction);
        }

        void BuildBinaryExpression(Stack<ICompiledStructure> stack, string op)
        {
            var operand1 = TakeValue(stack);
            var operand2 = TakeValue(stack);
            stack.Push(new BinaryExpression(op, operand2, operand1));
        }

        void BuildFunctionCall(Stack<ICompiledStructure> stack, string functionName, int argCount, bool external = false)
        {
            var args = new List<ICompiledStructure>();
            for (int i = 0; i < argCount; i++)
            {
                args.Insert(0, TakeValue(stack));
            }
            stack.Push(new FunctionCall(functionName, args, external));
        }

        static HashSet<string> _binaryOperators = new()
        {
            "+", "-", "/", "*", "%", "==", "<", ">", ">=", "<=", "!=", "&&", "||", "?", "!?", "^"
        };
    }

    public enum ParameterType { Regular, Divert, Ref }

    public class CallSignature {
        public CallSignature(ParameterType[] parameterTypes, bool isExternal)
            : this(parameterTypes, new bool[parameterTypes.Length], isExternal, isFunction: true)
        {
        }

        internal CallSignature(ParameterType[] parameterTypes, bool[] valueArguments, bool isExternal, bool isFunction)
        {
            ParameterTypes = parameterTypes;
            ValueArguments = valueArguments;
            IsExternal = isExternal;
            IsFunction = isFunction;
        }

        public ParameterType[] ParameterTypes { get; }
        internal bool[] ValueArguments { get; }
        public bool IsExternal { get; }
        internal bool IsFunction { get; }
    }

    public interface ICompiledStructure
    {
        void Decompile(StoryDecompiler dc);
    }

    class CompiledObject : ICompiledStructure
    {
        public Ink.Runtime.Object Obj { get; private set; }

        public CompiledObject(Ink.Runtime.Object obj)
        {
            Obj = obj;
        }

        public void Decompile(StoryDecompiler dc)
        {
            if (Obj is StringValue stringValue)
            {
                dc.WriteText(stringValue.value);
            }
            else if (Obj is ControlCommand controlCommand)
            {
                if (controlCommand.commandType == ControlCommand.CommandType.End)
                {
                    dc.Out("-> END\n");
                }
                else if (controlCommand.commandType == ControlCommand.CommandType.Done)
                {
                    if (!dc.IsGeneratedDone(Obj))
                        dc.Out("-> DONE\n");
                }
                else
                {
                    throw new NotSupportedException("Don't know how to decompile " + Obj);
                }
            }
            else if (Obj is Glue)
            {
                dc.Out("<>");
            }
            else if (Obj is Tag tag)
            {
                dc.WriteTag(tag.text);
            }
            else
            {
                throw new NotSupportedException("Don't know how to decompile " + Obj);
            }
        }
    }

    public class CompiledContainer : ICompiledStructure, IEnumerable<ICompiledStructure>
    {
        private readonly List<ICompiledStructure> content;

        public CompiledContainer(List<ICompiledStructure> content)
        {
            this.content = content;
        }

        public void Decompile(StoryDecompiler dc)
        {
            foreach (var child in content)
            {
                child.Decompile(dc);
            }
        }

        public int Count => content.Count;
        public ICompiledStructure At(int i) => content[i];
        public ICompiledStructure Last() => content.Count == 0 ? null : content[content.Count - 1];

        public void RemoveAt(int index)
        {
            content.RemoveAt(index);
        }

        public IEnumerator<ICompiledStructure> GetEnumerator()
        {
            return ((IEnumerable<ICompiledStructure>)content).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return ((IEnumerable)content).GetEnumerator();
        }
    }

    class CompiledKnot : ICompiledStructure
    {
        public CompiledKnot(string name, CompiledContainer content, List<string> parameters,
            bool isFunction)
        {
            Name = name;
            Content = content;
            Parameters = parameters;
            IsFunction = isFunction;
        }

        public string Name { get; }
        public CompiledContainer Content { get; }
        public List<string> Parameters { get; }
        public bool IsFunction { get; }

        public readonly List<CompiledStitch> Stitches = new();

        public void Decompile(StoryDecompiler dc)
        {
            dc.Signatures.TryGetValue(Name, out var signature);
            dc.EnsureNewLine();
            dc.Out("== ");
            if (IsFunction || signature?.IsFunction == true)
            {
                dc.Out("function ");
            }
            dc.Out(Name);
            dc.WriteParameterList(Name, Parameters);
            dc.Out(" ==\n");

            Content.Decompile(dc);

            foreach (var stitch in Stitches)
            {
                stitch.Decompile(dc);
            }
        }
    }

    class CompiledStitch : ICompiledStructure
    {
        private readonly string name;
        private readonly string qualifiedName;
        private readonly CompiledContainer container;
        private readonly List<string> parameters;

        public CompiledStitch(string name, string qualifiedName, CompiledContainer container, List<string> parameters)
        {
            this.name = name;
            this.qualifiedName = qualifiedName;
            this.container = container;
            this.parameters = parameters;
        }

        public void Decompile(StoryDecompiler dc)
        {
            dc.Out("= " + name);
            dc.WriteParameterList(qualifiedName, parameters);
            dc.EnsureNewLine();
            container.Decompile(dc);
        }
    }

    class CompiledValue : ICompiledStructure
    {
        public CompiledValue(Value value)
        {
            Value = value;
        }

        public Value Value { get; }

        public void Decompile(StoryDecompiler dc)
        {
            switch (Value)
            {
                case DivertTargetValue target:
                    dc.Out("-> " + dc.FormatDivertTarget(target));
                    break;
                case StringValue text:
                    dc.WriteQuotedString(new[] { new CompiledObject(text) });
                    break;
                case VariablePointerValue pointer:
                    dc.Out(pointer.variableName);
                    break;
                case IntValue integer:
                    dc.Out(integer.value.ToString(CultureInfo.InvariantCulture));
                    break;
                case FloatValue floating:
                    dc.Out(FormatFloat(floating.value));
                    break;
                case ListValue list:
                    WriteListLiteral(dc, list.value);
                    break;
                default:
                    dc.Out(Value.ToString());
                    break;
            }
        }

        private static void WriteListLiteral(StoryDecompiler dc, InkList list)
        {
            if (list.Count != 0)
            {
                dc.Out("(" + string.Join(", ", list.Keys.Select(item => item.fullName)) + ")");
                return;
            }
            var origins = list.originNames;
            if (origins?.Count > 1)
                throw new NotSupportedException("Cannot emit an empty literal from multiple lists");
            dc.Out((origins?.Count == 1 ? origins[0] : "") + "()");
        }

        private static string FormatFloat(float value)
        {
            if (!float.IsFinite(value))
                throw new NotSupportedException("Ink has no literal for a non-finite number");
            string text = value.ToString("R", CultureInfo.InvariantCulture);
            int exponentStart = text.IndexOf('E');
            if (exponentStart < 0)
                return text.Contains('.') ? text : text + ".0";

            // Ink v20 accepts decimal literals. Expand the round-trip representation rather
            // than rounding the value to a fixed number of decimal places.
            int exponent = int.Parse(text[(exponentStart + 1)..], CultureInfo.InvariantCulture);
            string sign = text.StartsWith('-') ? "-" : "";
            string mantissa = text[sign.Length..exponentStart];
            int point = mantissa.IndexOf('.');
            int position = (point < 0 ? mantissa.Length : point) + exponent;
            string digits = mantissa.Replace(".", "");
            if (position <= 0)
                return sign + "0." + new string('0', -position) + digits;
            if (position >= digits.Length)
                return sign + digits + new string('0', position - digits.Length) + ".0";
            return sign + digits.Insert(position, ".");
        }
    }

    class CompiledVarRef : ICompiledStructure
    {
        private readonly VariableReference varRef;

        public CompiledVarRef(VariableReference varRef)
        {
            this.varRef = varRef;
        }

        public void Decompile(StoryDecompiler dc)
        {
            if (varRef.name != null)
            {
                dc.Out(varRef.name);
            }
            else
            {
                dc.Out(varRef.pathStringForCount);
            }
        }
    }

    class UnaryExpression : ICompiledStructure
    {
        public UnaryExpression(string op, ICompiledStructure operand)
        {
            Op = op;
            Operand = operand;
        }

        public string Op { get; }
        public ICompiledStructure Operand { get; }

        public void Decompile(StoryDecompiler dc)
        {
            dc.Out(Op + " ");
            if (Operand is BinaryExpression)
            {
                dc.Out("(");
                Operand.Decompile(dc);
                dc.Out(")");
            }
            else
            {
                Operand.Decompile(dc);
            }
        }
    }

    class BinaryExpression : ICompiledStructure
    {
        public BinaryExpression(string op, ICompiledStructure operand1, ICompiledStructure operand2)
        {
            Op = op;
            Operand1 = operand1;
            Operand2 = operand2;
        }

        public string Op { get; }
        public ICompiledStructure Operand1 { get; }
        public ICompiledStructure Operand2 { get; }

        public void Decompile(StoryDecompiler dc)
        {
            if (Operand1 is BinaryExpression || Operand1 is UnaryExpression)
            {
                dc.Out("(");
            }
            Operand1.Decompile(dc);
            if (Operand1 is BinaryExpression || Operand1 is UnaryExpression)
            {
                dc.Out(")");
            }
            dc.Out(" " + Op + " ");
            if (Operand2 is BinaryExpression || Operand2 is UnaryExpression)
            {
                dc.Out("(");
            }
            Operand2.Decompile(dc);
            if (Operand2 is BinaryExpression || Operand2 is UnaryExpression)
            {
                dc.Out(")");
            }
        }
    }

    class FunctionCall : ICompiledStructure
    {
        public FunctionCall(string name, List<ICompiledStructure> operands, bool external = false)
        {
            Name = name;
            Operands = operands;
            IsExternal = external;
        }

        public string Name { get; }
        public List<ICompiledStructure> Operands { get; }
        public bool IsExternal { get; }

        public void Decompile(StoryDecompiler dc)
        {
            if (IsExternal)
                dc.RecordExternal(Name, Operands.Count);
            dc.Out(Name + "(");
            for (int i=0; i < Operands.Count; i++)
            {
                if (i > 0)
                {
                    dc.Out(", ");
                }
                Operands[i].Decompile(dc);
            }
            dc.Out(")");
        }
    }

    class DivertStatement : ICompiledStructure
    {
        public DivertStatement(Path targetPath, bool isTunnel, bool isThread, string variableDivertName, bool hasVariableTarget, Stack<ICompiledStructure> parameters = null)
        {
            TargetPath = targetPath;
            IsTunnel = isTunnel;
            IsThread = isThread;
            VariableDivertName = variableDivertName;
            HasVariableTarget = hasVariableTarget;
            Parameters = parameters != null ? parameters.ToArray() : new ICompiledStructure[0];
        }

        public Path TargetPath { get; }
        public bool IsTunnel { get; }
        public bool IsThread { get; }
        public string VariableDivertName { get; }
        public bool HasVariableTarget { get; }
        public ICompiledStructure[] Parameters { get; }

        public void Decompile(StoryDecompiler dc)
        {
            if (!IsGeneratedDivert(dc))
            {
                if (IsThread)
                {
                    dc.Out("<- ");
                }
                else
                {
                    dc.Out("-> ");
                }
                if (HasVariableTarget)
                {
                    dc.Out(VariableDivertName);
                }
                else
                {
                    dc.Out(dc.FormatTargetPath(TargetPath));
                }
                if (Parameters.Length != 0)
                {
                    dc.Out("(");
                    for (int i = 0; i < Parameters.Length; i++)
                    {
                        if (i > 0)
                        {
                            dc.Out(", ");
                        }
                        Parameters[Parameters.Length - i - 1].Decompile(dc);
                    }
                    dc.Out(")");
                }
                if (IsTunnel)
                {
                    dc.Out(" ->");
                }
                dc.Out("\n");
            }
        }


        private bool IsGeneratedDivert(StoryDecompiler dc)
        {
            if (HasVariableTarget)
            {
                return false;
            }
            SearchResult searchResult = dc.Story.ContentAtPath(TargetPath);
            return searchResult.correctObj switch
            {
                Container target when target.IsDone() => dc.IsGeneratedDone(target.content[0]),
                ControlCommand direct when direct.commandType == ControlCommand.CommandType.Done
                    => dc.IsGeneratedDone(direct),
                _ => false
            };
        }
    }

    class EmbeddedExpression : ICompiledStructure
    {
        private readonly ICompiledStructure expression;

        public EmbeddedExpression(ICompiledStructure expression)
        {
            this.expression = expression;
        }

        public void Decompile(StoryDecompiler dc)
        {
            dc.Out("{");
            expression.Decompile(dc);
            dc.Out("}");
        }
    }

    class StatementExpression : ICompiledStructure
    {
        private readonly ICompiledStructure expression;

        public StatementExpression(ICompiledStructure expression)
        {
            this.expression = expression;
        }

        public void Decompile(StoryDecompiler dc)
        {
            dc.EnsureNewLine();
            dc.Out("~ ");
            expression.Decompile(dc);
        }
    }

    class ReturnStatement : ICompiledStructure
    {
        private readonly ICompiledStructure returnValue;

        public ReturnStatement(ICompiledStructure returnValue)
        {
            this.returnValue = returnValue;
        }

        public void Decompile(StoryDecompiler dc)
        {
            dc.Out("return");
            if (returnValue is not VoidExpression)
            {
                dc.Out(" ");
                returnValue.Decompile(dc);
            }
        }
    }

    class TunnelOnwardsStatement : ICompiledStructure
    {
        private readonly DivertTargetValue target;
        private readonly ICompiledStructure[] arguments;

        public TunnelOnwardsStatement(DivertTargetValue target, ICompiledStructure[] arguments)
        {
            this.target = target;
            this.arguments = arguments;
        }

        public void Decompile(StoryDecompiler dc)
        {
            dc.Out("->->");
            if (target == null)
                return;
            dc.Out(" " + dc.FormatDivertTarget(target));
            if (arguments.Length == 0)
                return;
            dc.Out("(");
            for (int i = 0; i < arguments.Length; i++)
            {
                if (i != 0)
                    dc.Out(", ");
                arguments[i].Decompile(dc);
            }
            dc.Out(")");
        }
    }

    class VariableAssignmentExpression : ICompiledStructure
    {
        private readonly string variableName;
        private readonly ICompiledStructure initializer;
        private readonly bool global;
        private readonly bool isDeclaration;

        public VariableAssignmentExpression(string variableName, ICompiledStructure initializer,
            bool global, bool isDeclaration)
        {
            this.variableName = variableName;
            this.initializer = initializer;
            this.global = global;
            this.isDeclaration = isDeclaration;
        }
        public void Decompile(StoryDecompiler dc)
        {
            dc.EnsureNewLine();
            if (isDeclaration && global && dc.TryWriteListDeclaration(variableName, initializer))
                return;

            dc.Out(isDeclaration ? (global ? "VAR " : "~ temp ") : "~ ");
            dc.Out(variableName + " = ");
            initializer.Decompile(dc);
            dc.Out("\n");
        }
    }

    class ChoiceData : ICompiledStructure
    {
        public ChoiceData(ChoicePoint choice)
        {
            Choice = choice;
        }

        public CompiledContainer StartContent { get; set; }
        public CompiledContainer ChoiceOnlyContent { get; set; }
        public ICompiledStructure Condition { get; set; }
        public CompiledContainer InnerContent { get; set; }
        public ChoicePoint Choice { get; }

        public void Decompile(StoryDecompiler dc)
        {
            for (int i = 0; i < dc.ChoiceNesting; i++)
            {
                dc.Out("* ");
            }
            dc.Out(Choice.onceOnly ? "* " : "+ ");
            if (Condition != null)
            {
                dc.Out("{ ");
                Condition.Decompile(dc);
                dc.Out(" } ");
            }
            if (StartContent != null)
            {
                StartContent.Decompile(dc);
            }
            if (ChoiceOnlyContent != null)
            {
                dc.Out("[");
                ChoiceOnlyContent.Decompile(dc);
                dc.Out("]");
            }
            else if (StartContent != null && HasInlineInnerText(InnerContent))
            {
                // An empty pair of brackets keeps the suffix out of the displayed option.
                dc.Out("[]");
            }
            if (InnerContent != null)
            {
                dc.ChoiceNesting++;
                InnerContent.Decompile(dc);
                dc.ChoiceNesting--;
            }
        }

        private static bool HasInlineInnerText(CompiledContainer container)
        {
            var first = container?.FirstOrDefault();
            return first switch
            {
                CompiledObject { Obj: StringValue text } => !text.isNewline,
                CompiledObject { Obj: Glue } => true,
                EmbeddedExpression or ConditionalData or SequenceData => true,
                CompiledContainer nested => HasInlineInnerText(nested),
                _ => false
            };
        }
    }

    class WeaveData : ICompiledStructure
    {
        public WeaveData(List<ChoiceData> choices, CompiledContainer gatherContent, Path outerGatherPath)
        {
            Choices = choices;
            GatherContent = gatherContent;
            OuterGatherPath = outerGatherPath;
        }

        public List<ChoiceData> Choices { get; }
        public CompiledContainer GatherContent { get; set; }
        public Path OuterGatherPath { get; }

        public void Decompile(StoryDecompiler dc)
        {
            foreach (var choice in Choices)
            {
                choice.Decompile(dc);
            }
            if (GatherContent != null && !IsGeneratedGather(GatherContent))
            {
                for (int i = 0; i < dc.ChoiceNesting; i++)
                {
                    dc.Out("- ");
                }
                dc.Out("- ");
                GatherContent.Decompile(dc);
            }
        }

        private bool IsGeneratedGather(CompiledContainer containerRange)
        {
            return containerRange.Count == 1 &&
                containerRange.At(0) is CompiledObject obj &&
                obj.Obj.IsControlCommand(ControlCommand.CommandType.Done);
        }
    }

    class SequenceData : ICompiledStructure
    {
        public SequenceData(List<CompiledContainer> branches, bool cycle, bool shuffle) 
        {
            Branches = branches;
            Cycle = cycle;
            Shuffle = shuffle;
        }

        public List<CompiledContainer> Branches { get; }
        public bool Cycle { get; }
        public bool Shuffle { get; }

        public void Decompile(StoryDecompiler dc)
        {
            var branches = Branches;
            dc.Out("{");
            if (Cycle)
            {
                dc.Out("&");
            }
            else if (Shuffle)
            {
                dc.Out("~");
            }
            else if (branches.Count > 2 && branches[branches.Count - 1].Count == 0)
            {
                dc.Out("!");
                branches = branches.GetRange(0, branches.Count - 1);
            }
            var first = true;
            foreach (var branch in branches)
            {
                if (!first)
                {
                    dc.Out("|");
                }
                first = false;
                branch.Decompile(dc);
            }
            dc.Out("}");
        }
    }

    class ConditionalData : ICompiledStructure
    {
        public ConditionalData(List<ICompiledStructure> conditions, List<CompiledContainer> branches,
            ICompiledStructure discriminator = null)
        {
            Conditions = conditions;
            Branches = branches;
            Discriminator = discriminator;
        }

        public List<ICompiledStructure> Conditions { get; }
        public List<CompiledContainer> Branches { get; }
        public ICompiledStructure Discriminator { get; }

        public void Decompile(StoryDecompiler dc)
        {
            dc.Out("{");
            if (Discriminator != null)
            {
                Discriminator.Decompile(dc);
                dc.Out(":\n");
            }
            for (int i = 0; i < Conditions.Count; i++)
            {
                if (Conditions.Count > 1)
                {
                    dc.EnsureNewLine();
                    dc.Out("- ");
                }
                Conditions[i].Decompile(dc);
                dc.Out(":");
                Branches[i].Decompile(dc);
            }
            if (Branches.Count > Conditions.Count) 
            {
                if (IsMultiline())
                {
                    dc.EnsureNewLine();
                    dc.Out("- else:");
                }
                else
                {
                    dc.Out("|");
                }
                Branches[Branches.Count - 1].Decompile(dc);
            }
            if (IsMultiline())
            {
                dc.EnsureNewLine();
            }
            dc.Out("}");
        }

        private bool IsMultiline()
        {
            if (Conditions.Count > 1) return true;
            foreach (ICompiledStructure element in Branches)
            {
                if (IsMultilineElement(element))
                {
                    return true;
                }
            }
            return false;
        }

        private bool IsMultilineElement(ICompiledStructure element)
        {
            if (element is VariableAssignmentExpression || element is StatementExpression
                || element is CompiledObject { Obj: StringValue text } && text.value.Contains('\n'))
            {
                return true;
            }
            if (element is CompiledContainer container)
            {
                foreach (ICompiledStructure child in container)
                {
                    if (IsMultilineElement(child))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    class ContainerCursor
    {
        public Container Container { get; private set; }
        public int Index { get; private set; }
        private readonly List<Ink.Runtime.Object> content;

        public ContainerCursor(Container container, int startIndex = 0)
        {
            this.Container = container;
            this.content = container.content;
            this.Index = startIndex;
        }

        public bool AtEnd()
        {
            return Index >= content.Count;
        }

        public Ink.Runtime.Object Current => AtEnd() ? null : content[Index];

        public Ink.Runtime.Object TakeNext()
        {
            return content[Index++];
        }

        public bool SkipControlCommand(ControlCommand.CommandType commandType)
        {
            if (Index < content.Count &&
                content[Index] is ControlCommand command &&
                command.commandType == commandType)
            {
                Index++;
                return true;
            }
            return false;
        }

        public bool SkipToLabel(string label)
        {
            while (Index < content.Count)
            {
                if (content[Index] is Container child && child.name == label)
                {
                    Index++;
                    return true;
                }
                Index++;
            }
            return false;
        }

        public bool SkipToMatchingEvalEnd()
        {
            int evalContextDepth = 0;
            while (Index < content.Count)
            {
                if (content[Index] is ControlCommand command)
                {
                    if (command.commandType == ControlCommand.CommandType.EvalStart)
                    {
                        evalContextDepth++;
                    }
                    else if (command.commandType == ControlCommand.CommandType.EvalEnd)
                    {
                        if (evalContextDepth == 0)
                        {
                            Index++;
                            return true;
                        }
                        else 
                        {
                            evalContextDepth--;
                        }
                    }
                }
                Index++;
            }
            return false;
        }
    }

    public static class InkExtensions
    {
        public static bool IsControlCommand(this Ink.Runtime.Object obj, ControlCommand.CommandType type)
        {
            return obj is ControlCommand cmd && cmd.commandType == type;
        }

        public static bool IsDone(this Container container)
        {
            return container.content.Count > 0 &&
                container.content[0].IsControlCommand(ControlCommand.CommandType.Done);
        }
    }
}
