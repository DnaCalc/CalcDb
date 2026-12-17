using CalcDb.Evidence;

namespace CalcDb.Corpus;

/// <summary>
/// The object-script transformation vocabulary of the reducer (II-15 §23, T-EVID-31): which top-level operations of a
/// question's program may be removed, and what must stay when they are. An object-script reducer removes calls only if
/// the remaining object construction and ownership stay meaningful, so:
/// <list type="bullet">
/// <item>An operation that binds a name is kept while any kept operation uses that binding (its <em>reaching definition</em>
/// in the original program: the last earlier operation that bound the name).</item>
/// <item>A <c>release</c> follows its object: it is kept exactly when the operation that bound the released name is kept, and
/// is never removed alone.</item>
/// <item>Creation, activation, opening, file and module observations, barriers, native operations and compound operations
/// (<c>loopUntil</c>, <c>forEachItem</c>, <c>enumerate</c>, <c>onThread</c>) always stay; what they use stays with them.</item>
/// <item>Only <c>invoke</c>, <c>describeType</c> and <c>queryInterfaces</c> are removable units.</item>
/// <item>The operation the defining failure falls on (the anchor) always stays.</item>
/// </list>
/// Operation indices are always those of the original program, so a chain stays readable as the program shrinks.
/// </summary>
public sealed class ReductionProgram
{
    private readonly Operation[] _ops;
    private readonly int[][] _needs;
    private readonly string[][] _binds;
    private readonly string?[] _releaseTarget;
    private readonly bool[] _alwaysKept;

    /// <summary>The removable units, as original operation indices in program order.</summary>
    public IReadOnlyList<int> Units { get; }

    public Question Original { get; }

    public ReductionProgram(Question original, int anchor)
    {
        if (original.Peers.Count > 0)
        {
            throw new ArgumentException("A question with further participants cannot be reduced: its barriers order the participants.", nameof(original));
        }
        Original = original;
        _ops = [.. original.Program];
        _needs = new int[_ops.Length][];
        _binds = new string[_ops.Length][];
        _releaseTarget = new string?[_ops.Length];
        _alwaysKept = new bool[_ops.Length];
        var reachingDefs = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var allBinders = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var units = new List<int>();
        for (int i = 0; i < _ops.Length; i++)
        {
            Operation op = _ops[i];
            var needs = new SortedSet<int>();
            foreach (string name in Uses(op))
            {
                if (reachingDefs.TryGetValue(name, out List<int>? defs))
                {
                    foreach (int def in defs)
                    {
                        needs.Add(def);
                    }
                }
            }
            _needs[i] = [.. needs];
            if (op is Release release)
            {
                // Follows any prior candidate binder of release.Target; an unbound target has no prior binder and stays.
                if (allBinders.TryGetValue(release.Target, out List<int>? priorBinders) && priorBinders.Count > 0)
                {
                    _releaseTarget[i] = release.Target;
                    _needs[i] = [];
                }
                else
                {
                    _alwaysKept[i] = true;
                }
            }
            else if (op is Invoke or DescribeType or QueryInterfaces)
            {
                if (i == anchor)
                {
                    _alwaysKept[i] = true;
                }
                else
                {
                    units.Add(i);
                }
            }
            else
            {
                _alwaysKept[i] = true;
            }
            var boundHere = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in UnconditionalBinds(op))
            {
                boundHere.Add(name);
                reachingDefs[name] = [i];
                if (!allBinders.TryGetValue(name, out List<int>? list))
                {
                    allBinders[name] = list = [];
                }
                list.Add(i);
            }
            foreach (string name in ConditionalBodyBinds(op))
            {
                boundHere.Add(name);
                if (!reachingDefs.TryGetValue(name, out List<int>? defs))
                {
                    reachingDefs[name] = defs = [];
                }
                if (!defs.Contains(i))
                {
                    defs.Add(i);
                }
                if (!allBinders.TryGetValue(name, out List<int>? list))
                {
                    allBinders[name] = list = [];
                }
                if (!list.Contains(i))
                {
                    list.Add(i);
                }
            }
            _binds[i] = [.. boundHere];
        }
        Units = units;
    }

    /// <summary>
    /// The operations a candidate keeps when it keeps these units: every always-kept operation, the units, every operation
    /// a kept operation needs, and the releases of kept objects. Returned as original operation indices, in order.
    /// </summary>
    public IReadOnlyList<int> Closure(IEnumerable<int> keptUnits)
    {
        var kept = new bool[_ops.Length];
        var work = new Stack<int>();
        void Keep(int i)
        {
            if (!kept[i])
            {
                kept[i] = true;
                work.Push(i);
            }
        }
        for (int i = 0; i < _ops.Length; i++)
        {
            if (_alwaysKept[i])
            {
                Keep(i);
            }
        }
        foreach (int unit in keptUnits)
        {
            Keep(unit);
        }
        while (work.Count > 0)
        {
            foreach (int need in _needs[work.Pop()])
            {
                Keep(need);
            }
        }
        // Keep Release(target) at i whenever any prior kept binder of target before i has not already been released
        // by an earlier kept Release(target) between that binder and i.
        var liveBindings = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < _ops.Length; i++)
        {
            if (kept[i])
            {
                foreach (string name in _binds[i])
                {
                    liveBindings.Add(name);
                }
                if (_ops[i] is Release keptRelease)
                {
                    liveBindings.Remove(keptRelease.Target);
                }
            }
            else if (_releaseTarget[i] is { } target && liveBindings.Contains(target))
            {
                kept[i] = true;
                liveBindings.Remove(target);
            }
        }
        return [.. Enumerable.Range(0, _ops.Length).Where(i => kept[i])];
    }

    /// <summary>The units a candidate keeps (those of <paramref name="operations"/> that are removable).</summary>
    public IReadOnlyList<int> UnitsOf(IReadOnlyList<int> operations) => [.. Units.Where(u => operations.Contains(u))];

    /// <summary>Why a unit cannot be removed alone: an operation of the program that needs it, or null when it can.</summary>
    public int? RequiredBy(int unit, IReadOnlyList<int> operations)
    {
        foreach (int i in operations)
        {
            if (i != unit && Array.IndexOf(_needs[i], unit) >= 0)
            {
                return i;
            }
        }
        return null;
    }

    /// <summary>The question with only these operations (original indices). Labels stay; the key changes with the program.</summary>
    public Question Build(IReadOnlyList<int> operations) => Original with { Program = [.. operations.Select(i => _ops[i])] };

    private static IEnumerable<string> UnconditionalBinds(Operation op) => op switch
    {
        CreateObject c => [c.Bind],
        Invoke { Bind: { } b } => [b],
        Activate a => [a.Bind],
        TypeCreate t => [t.Bind],
        NativeOpen n => [n.Bind],
        _ => [],
    };

    private static IEnumerable<string> ConditionalBodyBinds(Operation op) => op switch
    {
        // Worker/Program.cs executes LoopUntil.Body directly against the apartment's bound map without lexical scoping;
        // ForEachItem.Body and Enumerate.Body likewise execute in the outer scope while implicitly releasing only their loop variable.
        LoopUntil loop => BodyBinds(loop.Body),
        ForEachItem each => BodyBinds(each.Body).Where(n => n != each.Bind),
        Enumerate en => BodyBinds(en.Body).Where(n => n != en.Bind),
        // OnThread creates its own ApartmentScope and releases it on exit.
        _ => [],
    };

    private static IEnumerable<string> BodyBinds(IReadOnlyList<Operation> body) =>
        body.SelectMany(op => UnconditionalBinds(op).Concat(ConditionalBodyBinds(op)));

    private static IEnumerable<string> Uses(Operation op)
    {
        switch (op)
        {
            case Invoke invoke:
                yield return invoke.Target;
                foreach (string name in invoke.Args.Concat(invoke.Named?.Select(n => n.Value) ?? []).SelectMany(ObjectNames))
                {
                    yield return name;
                }
                break;
            case Release release:
                yield return release.Target;
                break;
            case DescribeType d:
                yield return d.Target;
                break;
            case QueryInterfaces q:
                yield return q.Target;
                break;
            case LoopUntil loop:
                yield return loop.Target;
                foreach (string name in BodyUses(loop.Body))
                {
                    yield return name;
                }
                break;
            case ForEachItem each:
                yield return each.Target;
                foreach (string name in BodyUses(each.Body).Where(n => n != each.Bind))
                {
                    yield return name;
                }
                break;
            case Enumerate e:
                yield return e.Target;
                foreach (string name in BodyUses(e.Body).Where(n => n != e.Bind))
                {
                    yield return name;
                }
                break;
            case OnThread t:
                foreach (string name in BodyUses(t.Body))
                {
                    yield return name;
                }
                break;
            case TypeCreate tc:
                yield return tc.Target;
                break;
            case Advise a:
                yield return a.Target;
                break;
            case ClaimProcess cp:
                yield return cp.Target;
                break;
            case NativeRead r:
                yield return r.Handle;
                break;
            case NativeLockScan s:
                yield return s.Handle;
                break;
            case NativeClose c:
                yield return c.Handle;
                break;
        }
    }

    private static IEnumerable<string> BodyUses(IReadOnlyList<Operation> body) => body.SelectMany(Uses);

    private static IEnumerable<string> ObjectNames(Arg arg) => arg switch
    {
        ObjectArg o => [o.Name],
        ByRefArg b => ObjectNames(b.Inner),
        _ => [],
    };
}
