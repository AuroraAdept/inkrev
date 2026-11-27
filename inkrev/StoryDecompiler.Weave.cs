using System;
using System.Collections.Generic;
using System.Linq;
using Ink.Runtime;
using Command = Ink.Runtime.ControlCommand.CommandType;

namespace inkrev
{
    public partial class StoryDecompiler
    {
        private readonly Dictionary<Container, Container> gatherScopes = new();
        private readonly Dictionary<Container, string> weaveAddresses = new();
        private readonly Dictionary<Container, string> choiceLabels = new();
        private Dictionary<Container, string> flowAddresses;

        private static int FindChoiceIndex(Container container, int index, int limit)
        {
            if (index >= limit)
                return -1;

            var content = container.content;
            int choiceIndex = index;
            if (content[index].IsControlCommand(Command.EvalStart))
            {
                int evaluationEnd = FindMatchingEnd(container, index, limit, Command.EvalStart, Command.EvalEnd);
                if (evaluationEnd < 0)
                    return -1;
                choiceIndex = evaluationEnd + 1;
            }
            return choiceIndex < limit && content[choiceIndex] is ChoicePoint ? choiceIndex : -1;
        }

        private ChoiceData AnalyzeChoice(Container container, ref int index, int limit)
        {
            int choiceIndex = FindChoiceIndex(container, index, limit);
            if (choiceIndex < 0)
                return null;
            var choice = (ChoicePoint)container.content[choiceIndex];
            int evaluationEnd = choiceIndex - 1;
            if (choiceIndex == index && (choice.hasStartContent || choice.hasChoiceOnlyContent || choice.hasCondition))
                throw new NotSupportedException($"Choice has no operand evaluation at {container.path}");

            var choiceTarget = Story.ContentAtPath(choice.pathOnChoice).correctObj as Container
                ?? throw new NotSupportedException($"Missing choice target {choice.pathOnChoice}");
            // An invisible default with no operands is encoded as the ChoicePoint alone.
            var result = new ChoiceData(choice, choiceLabels.GetValueOrDefault(choiceTarget));
            var cursor = new ContainerCursor(container, index + 1);
            if (choice.hasStartContent)
            {
                if (!container.namedContent.TryGetValue("s", out var start) || start is not Container startContent)
                    throw new NotSupportedException($"Missing choice start content at {container.path}");
                result.StartContent = AnalyzeContainer(startContent, 0, startContent.content.Count - 1);
                if (cursor.SkipToLabel("$r1"))
                    cursor.SkipControlCommand(Command.EndString);
            }
            if (choice.hasChoiceOnlyContent)
            {
                int stringEnd = FindMatchingEnd(container, cursor.Index, evaluationEnd,
                    Command.BeginString, Command.EndString);
                if (stringEnd < 0)
                    throw new NotSupportedException($"Unclosed choice text at {container.path}");
                result.ChoiceOnlyContent = AnalyzeContainer(container, cursor.Index + 1, stringEnd);
                cursor = new ContainerCursor(container, stringEnd + 1);
            }
            if (choice.hasCondition)
                result.Condition = AnalyzeExpression(container, cursor.Index, evaluationEnd);

            var targetCursor = new ContainerCursor(choiceTarget);
            if (choice.hasStartContent)
                targetCursor.SkipToLabel("$r2");
            result.InnerContent = AnalyzeContainer(choiceTarget, targetCursor.Index);
            index = choiceIndex + 1;
            return result;
        }

        private WeaveData AnalyzeWeave(Container container, ref int index, int limit)
        {
            var choices = new List<ChoiceData>();
            int next = index;
            while (next < limit)
            {
                ChoiceData choice;
                if (container.content[next] is Container child)
                {
                    if (child.hasValidName)
                        break;
                    // A single-choice weave can look like a wrapper. Only unwrap a
                    // complete choice whose branch belongs to the containing weave.
                    int choiceIndex = FindChoiceIndex(child, 0, child.content.Count);
                    if (choiceIndex < 0 || choiceIndex + 1 != child.content.Count)
                        break;
                    var point = (ChoicePoint)child.content[choiceIndex];
                    var target = Story.ContentAtPath(point.pathOnChoice).correctObj;
                    if (!ReferenceEquals(target?.parent, container))
                        break;
                    int inside = 0;
                    choice = AnalyzeChoice(child, ref inside, child.content.Count);
                    next++;
                }
                else
                {
                    choice = AnalyzeChoice(container, ref next, limit);
                    if (choice == null)
                        break;
                }
                choices.Add(choice);
            }
            if (choices.Count == 0)
                return null;

            Container scope = GetWeaveScope(container);
            var ends = new List<(CompiledContainer Body, DivertStatement Edge)>();
            foreach (var choice in choices)
                CollectLooseEnds(choice.InnerContent, ends);

            // A gather belongs to its weave, even when a nested choice flows into it.
            // Branches that terminate elsewhere do not prevent reconstructing that join.
            var incoming = new List<(CompiledContainer Body, Container Target)>();
            foreach (var (body, edge) in ends)
            {
                if (edge.TargetPath == null || Story.ContentAtPath(edge.TargetPath).correctObj == null)
                    continue;
                // Normalising a relative path can replace a gather with its first
                // named child. The pointer still records which container was entered.
                var pointer = edge.TargetPointer;
                var target = pointer.index == 0 ? pointer.container : null;
                if (target != null && IsGather(target) && ReferenceEquals(target.parent, scope)
                    && !ReferenceEquals(container, target) && !scope.content.Contains(target))
                    incoming.Add((body, target));
            }

            GatherData gather = null;
            var joins = incoming.Select(item => item.Target).Distinct().ToList();
            if (joins.Count == 1)
            {
                // Multiple source paths into one gather are permitted. The compiler will
                // recreate the omitted terminal diverts from these loose ends.
                foreach (var body in incoming.Select(item => item.Body).Distinct())
                    body.RemoveAt(body.Count - 1);
                gather = AnalyzeGather(joins[0], scope);
            }

            index = next;
            return new WeaveData(choices, gather);
        }

        private static void CollectLooseEnds(CompiledContainer body,
            List<(CompiledContainer Body, DivertStatement Edge)> ends)
        {
            switch (body?.Last())
            {
                case DivertStatement { IsThread: false, IsTunnel: false, HasVariableTarget: false } edge
                    when edge.Parameters.Length == 0:
                    ends.Add((body, edge));
                    break;
                case CompiledContainer nested:
                    CollectLooseEnds(nested, ends);
                    break;
                case GatherData gather:
                    CollectLooseEnds(gather.Content, ends);
                    break;
                case WeaveData { Gather: not null } closed:
                    CollectLooseEnds(closed.Gather.Content, ends);
                    break;
                case WeaveData open:
                    foreach (var choice in open.Choices)
                        CollectLooseEnds(choice.InnerContent, ends);
                    break;
            }
        }

        private Container GetWeaveScope(Container container)
            => gatherScopes.TryGetValue(container, out var scope) ? scope : container;

        private bool IsGather(Container container)
            => IsGeneratedGatherName(container.name)
                || (IsSourceName(container.name) && !GetFlowAddresses().ContainsKey(container));

        private GatherData AnalyzeGather(Container gather, Container scope)
        {
            gatherScopes[gather] = scope;
            string label = IsGeneratedGatherName(gather.name) ? null : gather.name;
            if (label != null)
                weaveAddresses[gather] = QualifyLabel(gather, label);
            return new GatherData(label, AnalyzeContainer(gather));
        }

        private static bool IsSourceName(string name)
            => !string.IsNullOrEmpty(name) && !name.StartsWith("$", StringComparison.Ordinal)
                && !name.Contains('-') && !name.Contains(' ') && !name.Contains('.');

        private string QualifyLabel(Container gather, string label)
        {
            var flows = GetFlowAddresses();
            for (var owner = gather.parent as Container; owner != null; owner = owner.parent as Container)
                if (flows.TryGetValue(owner, out string name))
                    return $"{name}.{label}";
            return label;
        }

        private Dictionary<Container, string> GetFlowAddresses()
        {
            if (flowAddresses != null)
                return flowAddresses;
            flowAddresses = new Dictionary<Container, string>();
            var knots = Story.mainContentContainer.namedOnlyContent;
            if (knots == null)
                return flowAddresses;

            foreach (var (knotName, node) in knots)
            {
                if (!IsSourceName(knotName) || node is not Container knot)
                    continue;
                flowAddresses.Add(knot, knotName);
                if (knot.namedOnlyContent == null)
                    continue;
                foreach (var (name, child) in knot.namedOnlyContent)
                    if (IsSourceName(name) && child is Container stitch)
                        flowAddresses.Add(stitch, $"{knotName}.{name}");
            }
            return flowAddresses;
        }

        private void PrepareChoiceLabels()
        {
            choiceLabels.Clear();
            var candidates = new HashSet<Container>();
            var references = new HashSet<Container>();
            var usedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var obj in RuntimeObjects())
            {
                switch (obj)
                {
                    case ChoicePoint choice when Story.ContentAtPath(choice.pathOnChoice).correctObj is Container body:
                        candidates.Add(body);
                        break;
                    case Divert { isExternal: true } external:
                        usedNames.Add(external.targetPath?.componentsString);
                        break;
                    case Divert { hasVariableTarget: false } edge:
                        CollectReference(edge.targetPath);
                        break;
                    case DivertTargetValue target:
                        CollectReference(AbsolutePath(target, target.targetPath));
                        break;
                    case VariableReference { pathForCount: not null } count:
                        CollectReference(AbsolutePath(count, count.pathForCount));
                        break;
                    case VariableReference variable:
                        usedNames.Add(variable.name);
                        break;
                    case VariableAssignment assignment:
                        usedNames.Add(assignment.variableName);
                        break;
                    case VariablePointerValue pointer:
                        usedNames.Add(pointer.variableName);
                        break;
                    case Container { hasValidName: true } container:
                        usedNames.Add(container.name);
                        break;
                }
            }

            if (Story.listDefinitions != null)
                foreach (var list in Story.listDefinitions.lists)
                    foreach (var item in list.items.Keys)
                        usedNames.Add(item.itemName);

            // The compiler stores choice bodies under c-N and discards author labels.
            // Restore labels for bodies that are referenced independently of the choice.
            int next = 0;
            foreach (var body in candidates.Where(references.Contains)
                         .OrderBy(target => target.path.componentsString, StringComparer.Ordinal))
            {
                string label;
                do
                    label = $"inkrev_choice_{++next}";
                while (!usedNames.Add(label));
                choiceLabels.Add(body, label);
            }

            void CollectReference(Path path)
            {
                if (path != null && !path.isRelative
                    && ResolveNamedEntry(path, EntryPathLength(path)) is Container entry)
                    references.Add(entry);
            }
        }

        private IEnumerable<Ink.Runtime.Object> RuntimeObjects()
        {
            var pending = new Stack<Ink.Runtime.Object>();
            pending.Push(Story.mainContentContainer);
            while (pending.TryPop(out var obj))
            {
                yield return obj;
                if (obj is not Container container)
                    continue;
                foreach (var child in container.content)
                    pending.Push(child);
                if (container.namedOnlyContent is { } named)
                    foreach (var child in named.Values)
                        pending.Push(child);
            }
        }

        private static Path AbsolutePath(Ink.Runtime.Object origin, Path path)
            => path?.isRelative == true ? origin.ResolvePath(path).correctObj?.path : path;

        private static int EntryPathLength(Path path)
        {
            int end = path.length;
            while (end > 0 && path.GetComponent(end - 1).index == 0)
                end--;
            return end;
        }

        private Container ResolveNamedEntry(Path path, int length)
        {
            if (length == 0 || path.GetComponent(length - 1).isIndex)
                return null;
            var entry = length == path.length ? path
                : new Path(Enumerable.Range(0, length).Select(path.GetComponent));
            return Story.ContentAtPath(entry).correctObj as Container;
        }
    }
}
