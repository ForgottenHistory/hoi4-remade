using System.Collections.Generic;
using Hoi4.Diplomacy;
using Hoi4.Modifiers;
using Hoi4.Research;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: a trigger function with its tree: the same trigger as data (the converter's `visible_tree`,
    /// hoi4_focus.data_tree_field, or a tooltip's `available_tt`), which C# answers first.
    ///
    /// Lua is slow next to C# (~1 µs a call, ~0.8 µs more for each method a script calls), and most triggers asked
    /// of every country weekly fail on a cheap fact (a tag, a flag, a focus, a government, a war). The tree is
    /// answered in C# with three values: yes, no, or open, where it meets something C# doesn't answer (an
    /// iterator, an `if`, a scripted trigger, a scope it can't name, a block value). Open goes to the function,
    /// once; yes and no never run Lua. Pure triggers, so the answer is the function's (Hoi4Bridge `triggers`
    /// checks every decision's trees against their functions).
    /// </summary>
    public readonly struct Hoi4Trigger
    {
        public readonly ScriptFunctionRef Function;
        internal readonly Hoi4Script.TriggerNode Tree;   // null: only the function answers
        internal readonly bool FromIsState;              // FROM is a state (a state_target decision), not a country

        internal Hoi4Trigger(ScriptFunctionRef function, Hoi4Script.TriggerNode tree, bool fromIsState)
        { Function = function; Tree = tree; FromIsState = fromIsState; }

        public bool IsValid => Function.IsValid;
        public bool HasTree => Tree != null;

        public static implicit operator ScriptFunctionRef(Hoi4Trigger t) => t.Function;

        /// <summary>The owner's trigger function FIELD with its tree (FIELD_tree, else TREE: a tooltip's tree).
        /// fromIsState: FROM is a state (a state_target decision), not a country.</summary>
        public static Hoi4Trigger Read(ScriptTable owner, string field, string tree = null, bool fromIsState = false)
        {
            var f = owner.Function(field);
            if (!f.IsValid) return default;
            var t = owner.Table(field + "_tree");
            if (!t.IsValid && tree != null) t = owner.Table(tree);
            return new Hoi4Trigger(f, t.IsValid ? Hoi4Script.CompileTrigger(t) : null, fromIsState);
        }
    }

    public static partial class Hoi4Script
    {
        // three-valued answers: open means the tree can't tell and the function decides
        internal const int No = 0, Yes = 1, Open = 2;
        static int YesNo(bool b) => b ? Yes : No;

        /// <summary>Trigger answers so far: by the tree in C#, and open ones the function gave (cost diagnostics).</summary>
        public static long TreeAnswers, TreeOpen;

        public static bool Test(Hoi4Trigger trigger, ushort country)
        {
            if (!trigger.IsValid) return true;
            int r = Answer(trigger, country, 0);
            return r != Open ? r == Yes : Test(trigger.Function, country);
        }

        public static bool Test(Hoi4Trigger trigger, ushort country, ushort from)
        {
            if (!trigger.IsValid) return true;
            int r = Answer(trigger, country, from);
            return r != Open ? r == Yes : Test(trigger.Function, country, from);
        }

        /// <summary>TestSure: only the tree's no is taken as it is (a function's yes also needs every call it made
        /// to be one the game has).</summary>
        public static bool TestSure(Hoi4Trigger trigger, ushort country)
        {
            if (!trigger.IsValid || Answer(trigger, country, 0) == No) return false;
            return TestSure(trigger.Function, country);
        }

        public static bool TestSure(Hoi4Trigger trigger, ushort country, ushort from)
        {
            if (!trigger.IsValid || Answer(trigger, country, from) == No) return false;
            return TestSure(trigger.Function, country, from);
        }

        /// <summary>The tree's own answer (yes, no or open), for checking it against the function.</summary>
        internal static int Answer(Hoi4Trigger trigger, ushort country, ushort from)
        {
            if (trigger.Tree == null || !IsReady) return Open;
            var x = new TriggerContext
            {
                Root = new TriggerScope(false, country),
                From = trigger.FromIsState ? new TriggerScope(true, from == 0 ? -1 : from) : new TriggerScope(false, from),
            };
            int r = trigger.Tree.Eval(in x, x.Root, TriggerScope.None);
            if (r == Open) TreeOpen++; else TreeAnswers++;
            return r;
        }

        /// <summary>The tree's answer next to the function's, for one country and target (null: no tree, or open).</summary>
        public static bool? TreeAnswer(Hoi4Trigger trigger, ushort country, ushort from)
        {
            int r = Answer(trigger, country, from);
            return r == Open ? (bool?)null : r == Yes;
        }

        // ---- the tree --------------------------------------------------------------------------------------

        internal readonly struct TriggerScope
        {
            public readonly bool IsState;
            public readonly int Id;      // a country (0: none) or a state (-1: none)
            public TriggerScope(bool isState, int id) { IsState = isState; Id = id; }
            public static readonly TriggerScope None = new TriggerScope(false, 0);
            public bool Valid => IsState ? Id > 0 : Id != 0;
        }

        // ROOT and FROM: in a scripted trigger, ROOT is the scope it is called on and FROM none (as its method runs it)
        internal struct TriggerContext
        {
            public TriggerScope Root, From;
        }

        internal abstract class TriggerNode
        {
            internal abstract int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev);
            /// <summary>How costly it is to answer: 0 plain checks, 1 a scripted trigger, 2 an iterator (or holding one).</summary>
            internal virtual int Weight => 0;
        }

        /// <summary>While set, what left answers open, by name (a trigger, an iterator, a scope...): what to answer in
        /// C# next (Hoi4Bridge `triggers`).</summary>
        public static Dictionary<string, long> OpenReasons;

        // what the tree can't answer, with why
        sealed class OpenNode : TriggerNode
        {
            static readonly Dictionary<string, OpenNode> byReason = new Dictionary<string, OpenNode>();
            readonly string reason;
            OpenNode(string reason) { this.reason = reason; }
            internal static OpenNode For(string reason)
            {
                if (!byReason.TryGetValue(reason, out var n)) byReason[reason] = n = new OpenNode(reason);
                return n;
            }
            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                if (OpenReasons != null) { OpenReasons.TryGetValue(reason, out long k); OpenReasons[reason] = k + 1; }
                return Open;
            }
        }

        sealed class ConstNode : TriggerNode
        {
            internal readonly int Value;
            internal ConstNode(bool value) { Value = YesNo(value); }
            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev) => Value;
        }

        // all (AND), any (OR), none (NOR: HOI4's NOT)
        sealed class GroupNode : TriggerNode
        {
            internal readonly char Kind;     // 'a'll, 'o'r (any), 'n'one
            internal readonly TriggerNode[] Children;
            readonly int weight;
            internal GroupNode(char kind, TriggerNode[] children)
            {
                // cheap children first: a group's answer doesn't depend on their order (a no, or a yes, decides either
                // way; open otherwise), and a cheap one often decides before an iterator over every country runs
                // (events that happen on their own are checked for every country: MTG_naval_treaty.10's any_country)
                Kind = kind;
                Children = (TriggerNode[])children.Clone();
                var keys = new int[Children.Length];
                for (int i = 0; i < keys.Length; i++) { keys[i] = Children[i].Weight * 4096 + i; weight = System.Math.Max(weight, Children[i].Weight); }
                System.Array.Sort(keys, Children);
            }
            internal override int Weight => weight;

            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                bool open = false;
                // all: a no decides; any: a yes decides; none: a yes decides (no)
                int decides = Kind == 'a' ? No : Yes;
                foreach (var c in Children)
                {
                    int r = c.Eval(in x, self, prev);
                    if (r == decides) return Kind == 'n' ? No : r;
                    if (r == Open) open = true;
                }
                if (open) return Open;
                return Kind == 'o' ? No : Yes;
            }
        }

        // count_triggers: at least Need of them
        sealed class CountNode : TriggerNode
        {
            readonly int need;
            internal readonly TriggerNode[] Children;
            internal CountNode(int need, TriggerNode[] children) { this.need = need; Children = children; }
            internal override int Weight { get { int w = 0; foreach (var c in Children) w = System.Math.Max(w, c.Weight); return w; } }

            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                int yes = 0, open = 0;
                foreach (var c in Children)
                {
                    int r = c.Eval(in x, self, prev);
                    if (r == Yes) { if (++yes >= need) return Yes; }
                    else if (r == Open) open++;
                }
                return yes + open < need ? No : Open;
            }
        }

        // a scope block: its nodes (all of them) about another country or state
        sealed class ScopeNode : TriggerNode
        {
            readonly TriggerRef target;
            internal readonly GroupNode Body;
            internal ScopeNode(TriggerRef target, TriggerNode[] children) { this.target = target; Body = new GroupNode('a', children); }
            internal override int Weight => Body.Weight;

            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                var to = target.Scope(in x, self, prev);
                return to.Valid ? Body.Eval(in x, to, self) : Open;
            }
        }

        internal delegate int LeafCheck(in TriggerContext x, TriggerScope self, TriggerScope prev);

        // a trigger: about a country (or a state), or about no scope (global flags)
        sealed class LeafNode : TriggerNode
        {
            readonly int on;   // 0 a country, 1 a state, 2 either (the check looks at the scope's kind), 3 none
            readonly LeafCheck check;
            internal LeafNode(int on, LeafCheck check) { this.on = on; this.check = check; }

            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                if (on < 2 && (self.IsState != (on == 1) || !self.Valid)) return Open;
                if (on == 2 && !self.Valid) return Open;
                return check(in x, self, prev);
            }
        }

        /// <summary>A value naming a scope: a tag, a state id, ROOT, FROM, THIS or PREV.</summary>
        internal readonly struct TriggerRef
        {
            // 't'ag, 's'tate, 'r'oot, 'f'rom, 'h' this, 'p'rev, 'e'vent target; of the scope: 'o'wner, 'c'ontroller,
            // capital_scope 'k', o'v'erlord, faction 'l'eader; 0: none
            readonly char kind;
            readonly string tag;
            readonly int state;
            TriggerRef(char kind, string tag = null, int state = 0) { this.kind = kind; this.tag = tag; this.state = state; }
            public bool Valid => kind != 0;

            public static TriggerRef Of(ScriptValue v)
            {
                if (v.Kind == ScriptValueKind.Number) { double n = v.Number(); return n >= 1 && n == (int)n ? new TriggerRef('s', state: (int)n) : default; }
                return v.Kind == ScriptValueKind.String ? Of(v.String) : default;
            }

            public static TriggerRef Of(string s)
            {
                if (string.IsNullOrEmpty(s)) return default;
                switch (s.ToUpperInvariant())
                {
                    case "ROOT": return new TriggerRef('r');
                    case "FROM": return new TriggerRef('f');
                    case "THIS": return new TriggerRef('h');
                    case "PREV": return new TriggerRef('p');
                    case "OWNER": return new TriggerRef('o');
                    case "CONTROLLER": return new TriggerRef('c');
                    case "CAPITAL_SCOPE": return new TriggerRef('k');
                    case "OVERLORD": return new TriggerRef('v');
                    case "FACTION_LEADER": return new TriggerRef('l');
                }
                if (int.TryParse(s, out int id) && id >= 1 && id.ToString() == s) return new TriggerRef('s', state: id);
                // a saved scope (save_event_target_as): a country, or a state when its name says so (as the converter)
                if (s.StartsWith("event_target:", System.StringComparison.OrdinalIgnoreCase) && s.IndexOf('.') < 0)
                    return new TriggerRef('e', tag: s.Substring(13), state: s.IndexOf("state", System.StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0);
                // a tag (HOI4's: a capital letter, two capitals or digits), or an alias of one (SPA)
                if (s.Length == 3 && char.IsUpper(s[0]) && (char.IsUpper(s[1]) || char.IsDigit(s[1])) && (char.IsUpper(s[2]) || char.IsDigit(s[2])))
                    return new TriggerRef('t', tag: s);
                return default;
            }

            public TriggerScope Scope(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                switch (kind)
                {
                    case 't': return new TriggerScope(false, Hoi4Script.Country(tag).Id);
                    case 's': return states.ContainsKey(state) ? new TriggerScope(true, state) : new TriggerScope(true, -1);
                    case 'r': return x.Root;
                    case 'f': return x.From;
                    case 'e':
                        if (eventTargets.TryGetValue(tag, out var o))
                            return o is StateScope st ? new TriggerScope(true, st.Id) : o is CountryScope ct ? new TriggerScope(false, ct.Id) : new TriggerScope(false, 0);
                        return state == 1 ? new TriggerScope(true, -1) : new TriggerScope(false, 0);
                    case 'h': return self;
                    case 'p': return prev;
                    // as the scopes' methods (owner, controller: a state's; capital, overlord, faction_leader: a country's)
                    case 'o': return self.IsState ? new TriggerScope(false, StateOwner(self.Id)) : new TriggerScope(false, 0);
                    case 'c': return self.IsState ? new TriggerScope(false, StateController(self.Id)) : new TriggerScope(false, 0);
                    case 'v': return !self.IsState ? new TriggerScope(false, Hoi4Diplomacy.OverlordOf((ushort)self.Id)) : new TriggerScope(false, 0);
                    case 'l': return !self.IsState ? new TriggerScope(false, Hoi4Diplomacy.FactionLeaderOf((ushort)self.Id)) : new TriggerScope(false, 0);
                    case 'k':
                        if (self.IsState) return new TriggerScope(true, -1);
                        int capital = Hoi4.Map.Hoi4Regions.State(Hoi4.Map.Hoi4Capitals.Of(Hoi4Script.Country((ushort)self.Id).Tag));
                        return new TriggerScope(true, states.ContainsKey(capital) ? capital : -1);
                    default: return new TriggerScope(false, 0);
                }
            }

            /// <summary>The country it names (0: none, or a state: the trigger is open).</summary>
            public ushort Country(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                var s = Scope(in x, self, prev);
                return s.IsState ? (ushort)0 : (ushort)s.Id;
            }

            /// <summary>The state it names (-1: none).</summary>
            public int State(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                if (kind == 's') return state;
                var s = Scope(in x, self, prev);
                return s.IsState ? s.Id : -1;
            }
        }

        /// <summary>A tree (the converter's { "all", node... }) as nodes; null when it can never answer.</summary>
        internal static TriggerNode CompileTrigger(ScriptTable tree)
        {
            var node = Compile(tree);
            return AlwaysOpen(node) ? null : node;
        }

        /// <summary>Whether the node can ever answer the value (yes or no), from its shape: an open node never does,
        /// an all is yes only when every child can be, a none (NOR) is yes only when every child can be no...</summary>
        static bool CanBe(TriggerNode n, int value) => n switch
        {
            OpenNode _ => false,
            ConstNode c => c.Value == value,
            GroupNode g when g.Kind == 'a' => value == Yes ? System.Array.TrueForAll(g.Children, c => CanBe(c, Yes)) : System.Array.Exists(g.Children, c => CanBe(c, No)),
            GroupNode g when g.Kind == 'o' => value == Yes ? System.Array.Exists(g.Children, c => CanBe(c, Yes)) : System.Array.TrueForAll(g.Children, c => CanBe(c, No)),
            GroupNode g => value == Yes ? System.Array.TrueForAll(g.Children, c => CanBe(c, No)) : System.Array.Exists(g.Children, c => CanBe(c, Yes)),
            ScopeNode sc => CanBe(sc.Body, value),
            _ => true,   // a trigger, an iterator, a count, a scripted trigger (compiled later)
        };

        static bool AlwaysOpen(TriggerNode n) => n switch
        {
            OpenNode _ => true,
            GroupNode g => g.Children.Length > 0 && System.Array.TrueForAll(g.Children, AlwaysOpen),
            ScopeNode sc => AlwaysOpen(sc.Body),
            IterNode it => AlwaysOpen(it.Body),
            CountNode c => System.Array.TrueForAll(c.Children, AlwaysOpen),
            _ => false,
        };

        static TriggerNode Compile(ScriptTable n)
        {
            string kind = n[1].String;
            if (kind == "all" || kind == "any" || kind == "none")
                return new GroupNode(kind == "all" ? 'a' : kind == "any" ? 'o' : 'n', Children(n, 2));
            if (n.Has("hidden")) return OpenNode.For("hidden/if");
            if (n.Has("tooltip")) return OpenNode.For("tooltip");
            if (n.Has("iter")) return Iterator(n);
            if (n.Has("count")) return new CountNode((int)n.Number("count", 1), Children(n, 1));
            if (n.Has("scope"))
            {
                var target = TriggerRef.Of(n.String("scope"));
                if (!target.Valid) return OpenNode.For("scope " + n.String("scope"));
                return new ScopeNode(target, Children(n, 1));
            }
            string t = n.String("t");
            return t != null ? Leaf(t, n.String("op") ?? "=", n["v"]) : OpenNode.For("node");
        }

        // ---- iterators: any_ / all_ of a country's states or countries (Iterators), or of every country or state

        static readonly Dictionary<string, System.Func<ushort, System.Collections.IList>> countryIterators =
            new Dictionary<string, System.Func<ushort, System.Collections.IList>>();

        static TriggerNode Iterator(ScriptTable n)
        {
            string name = n.String("iter");
            bool all = name.StartsWith("all_");
            string what = name.Substring(4);
            if (n.Bool("options")) return OpenNode.For(name + " (options)");
            var body = Children(n, 1);
            // a body C# can't answer would be walked for every item for nothing: the function decides at once
            if (body.Length > 0 && System.Array.TrueForAll(body, AlwaysOpen)) return OpenNode.For(name + " (its triggers open)");
            if (what == "country") return new IterNode(all, null, (in TriggerContext x, TriggerScope s) => Existing(), body);
            if (what == "state") return new IterNode(all, null, (in TriggerContext x, TriggerScope s) => AllStates(), body);
            if (countryIterators.TryGetValue(what, out var of))
                return new IterNode(all, of, null, body);
            return OpenNode.For("iter " + name);
        }

        internal delegate System.Collections.IList GlobalItems(in TriggerContext x, TriggerScope self);

        sealed class IterNode : TriggerNode
        {
            readonly bool all;
            readonly System.Func<ushort, System.Collections.IList> ofCountry;   // the scope's (a country's) items
            readonly GlobalItems global;                                      // or every country or state
            internal readonly GroupNode Body;
            readonly bool canDecide;   // the body can give the answer that decides (any: a yes; all: a no)
            internal override int Weight => 2;
            internal IterNode(bool all, System.Func<ushort, System.Collections.IList> ofCountry, GlobalItems global, TriggerNode[] children)
            {
                this.all = all; this.ofCountry = ofCountry; this.global = global; Body = new GroupNode('a', children);
                canDecide = CanBe(Body, all ? No : Yes);
            }

            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                System.Collections.IList items;
                if (global != null) items = global(in x, self);
                else if (self.IsState || !self.Valid) return Open;
                else items = ofCountry((ushort)self.Id);
                // any: a yes decides; all: a no decides (none at all: any no, all yes)
                int decides = all ? No : Yes;
                bool open = false;
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var scope = item is StateScope st ? new TriggerScope(true, st.Id) : new TriggerScope(false, ((CountryScope)item).Id);
                    int r = Body.Eval(in x, scope, self);
                    if (r == decides) return r;
                    // an open item, and no item can decide: the answer is open whatever the rest are
                    if (r == Open) { if (!canDecide) return Open; open = true; }
                }
                return open ? Open : all ? Yes : No;
            }
        }

        // ---- scripted triggers: their trees, where a tree calls one -------------------------------------------

        sealed class ScriptedTrigger
        {
            public ScriptTable Tree;
            public bool OnCountry, OnState;   // the scope types it is a method of (a built-in of its name wins)
            public TriggerNode Node;
            public bool Compiling;
        }

        static readonly Dictionary<string, ScriptedTrigger> scriptedTriggers = new Dictionary<string, ScriptedTrigger>();

        /// <summary>LoadScripted: a scripted trigger's tree, and the scope types it was made a method of.</summary>
        static void AddScriptedTree(string name, ScriptTable tree, bool onCountry, bool onState)
        {
            if (tree.IsValid && (onCountry || onState))
                scriptedTriggers[name] = new ScriptedTrigger { Tree = tree, OnCountry = onCountry, OnState = onState };
        }

        sealed class ScriptedNode : TriggerNode
        {
            readonly ScriptedTrigger trigger;
            readonly bool negate;
            internal ScriptedNode(ScriptedTrigger trigger, bool negate) { this.trigger = trigger; this.negate = negate; }
            internal override int Weight => 1;

            internal override int Eval(in TriggerContext x, TriggerScope self, TriggerScope prev)
            {
                if (!self.Valid || !(self.IsState ? trigger.OnState : trigger.OnCountry)) return Open;
                // compiled at its first use (scripted triggers call each other; a cycle is open)
                if (trigger.Node == null)
                {
                    if (trigger.Compiling) return Open;
                    trigger.Compiling = true;
                    trigger.Node = Compile(trigger.Tree);
                    trigger.Compiling = false;
                }
                var y = new TriggerContext { Root = self, From = TriggerScope.None };
                int r = trigger.Node.Eval(in y, self, TriggerScope.None);
                return r == Open ? Open : negate ? Yes - r : r;
            }
        }

        static TriggerNode[] Children(ScriptTable n, int start)
        {
            var list = new List<TriggerNode>();
            for (int i = start; i <= n.Length; i++)
            {
                var c = n[i].Table;
                if (c.IsValid) list.Add(Compile(c));
            }
            return list.ToArray();
        }

        // ---- the triggers C# answers -----------------------------------------------------------------------
        // Each calls the same function as its script method (below and in the bindings), so the two agree.

        static TriggerNode Leaf(string t, string op, ScriptValue v)
        {
            bool isBool = v.Kind == ScriptValueKind.Boolean, flag = isBool && v.Truthy;
            string text = v.Kind == ScriptValueKind.String ? v.String : null;
            bool isNumber = v.Kind == ScriptValueKind.Number;
            double number = v.Number();
            var r = TriggerRef.Of(v);
            if (op != "=" && !isNumber) return OpenNode.For(t + " (compared)");

            // a country given as a value: open when it names none
            LeafNode OnCountry(System.Func<ushort, ushort, bool> f) =>
                !r.Valid ? null : new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                {
                    ushort other = r.Country(in x, s, p);
                    return other == 0 ? Open : YesNo(f((ushort)s.Id, other));
                });
            LeafNode OnState(System.Func<int, ushort, bool> f) =>
                !r.Valid ? null : new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                {
                    ushort other = r.Country(in x, s, p);
                    return other == 0 ? Open : YesNo(f(s.Id, other));
                });
            LeafNode StateArgOf(System.Func<ushort, int, bool> f) =>
                !r.Valid ? null : new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                {
                    int state = r.State(in x, s, p);
                    return state < 0 ? Open : YesNo(f((ushort)s.Id, state));
                });
            LeafNode Bool(System.Func<ushort, bool> f) =>
                !isBool ? null : new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(f((ushort)s.Id) == flag));
            LeafNode Text(int on, System.Func<int, bool> f) =>
                text == null ? null : new LeafNode(on, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(f(s.Id)));
            LeafNode Number(System.Func<ushort, double> f) =>
                !isNumber ? null : new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(Compare(op, f((ushort)s.Id), number)));

            LeafNode leaf = null;
            switch (t)
            {
                case "always": leaf = isBool ? new LeafNode(3, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(flag)) : null; break;
                case "has_global_flag": leaf = text == null ? null : new LeafNode(3, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(globalFlags.Live(text))); break;
                case "has_dlc": leaf = text == null ? null : new LeafNode(3, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(Hoi4.Hoi4Dlc.Owned(text))); break;
                case "country_exists":
                    leaf = r.Valid ? new LeafNode(3, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                    {
                        ushort c = r.Country(in x, s, p);
                        return c == 0 ? Open : YesNo(Exists(c));
                    }) : null;
                    break;
                // has_flag of the scope: a country's or a state's flags, by the scope's kind (the method is the scope's)
                case "has_country_flag":
                case "has_state_flag":
                    if (text == null && v.Kind == ScriptValueKind.Table && v.Table.String("flag") is string flagName)
                    {
                        // { flag, days, value }: not set is a no; set, the function compares days and value
                        leaf = new LeafNode(2, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                            (s.IsState ? HasStateFlag(s.Id, flagName) : HasFlag((ushort)s.Id, flagName)) ? Open : No);
                        break;
                    }
                    leaf = text == null ? null : new LeafNode(2, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                        YesNo(s.IsState ? HasStateFlag(s.Id, text) : HasFlag((ushort)s.Id, text)));
                    break;
                case "tag": leaf = OnCountry(IsTag); break;
                case "original_tag": leaf = OnCountry(IsOriginalTag); break;
                case "has_government":
                    if (text != null && System.Array.IndexOf(Hoi4Politics.Ideologies, text) >= 0)
                        leaf = new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(Hoi4Politics.Ruling((ushort)s.Id) == text));
                    else leaf = OnCountry(SameGovernment);
                    break;
                case "has_completed_focus":
                    leaf = text == null ? null : new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                    {
                        var focus = Hoi4.Focus.Hoi4Focus.Instance;
                        return focus == null || !focus.IsReady ? Open : YesNo(focus.HasCompleted((ushort)s.Id, text));
                    });
                    break;
                case "has_idea": leaf = Text(0, s => Hoi4Modifiers.HasIdea((ushort)s, text)); break;
                case "has_tech": leaf = Text(0, s => HasTech((ushort)s, text)); break;
                case "exists": leaf = Bool(ExistsNow); break;
                case "has_war": leaf = Bool(AtWar); break;
                case "has_war_with": leaf = OnCountry(AtWarWith); break;
                case "is_subject": leaf = Bool(c => Hoi4Diplomacy.OverlordOf(c) != 0); break;
                case "is_subject_of": leaf = OnCountry((c, o) => Hoi4Diplomacy.OverlordOf(c) == o); break;
                case "is_in_faction": leaf = Bool(c => Hoi4Diplomacy.FactionOf(c) != null); break;
                case "is_in_faction_with": leaf = OnCountry(Hoi4Diplomacy.SameFaction); break;
                case "is_faction_leader": leaf = Bool(Hoi4Diplomacy.IsFactionLeader); break;
                case "has_subject":
                    leaf = isBool ? Bool(c => Hoi4Diplomacy.SubjectsOf(c).Count > 0) : OnCountry((c, o) => Hoi4Diplomacy.OverlordOf(o) == c);
                    break;
                case "threat": leaf = !isNumber ? null : new LeafNode(3, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(Compare(op, Hoi4.War.Hoi4WorldTension.Share.ToDouble(), number))); break;
                case "has_capitulated": leaf = Bool(Capitulated); break;
                case "has_civil_war": leaf = Bool(Hoi4CivilWars.InCivilWar); break;
                case "is_major": leaf = Bool(Hoi4ResearchAI.IsMajor); break;
                case "is_ai": leaf = Bool(IsAI); break;
                case "owns_state": leaf = StateArgOf((c, st) => StateOwner(st) == c); break;
                case "controls_state": leaf = StateArgOf((c, st) => StateController(st) == c); break;
                case "has_full_control_of_state": leaf = StateArgOf(FullyControls); break;
                case "has_political_power": leaf = Number(c => Hoi4PoliticalPower.Of(c).ToDouble()); break;
                case "has_stability": leaf = Number(c => Hoi4Stability.Stability(c).ToDouble()); break;
                case "has_war_support": leaf = Number(c => Hoi4Stability.WarSupport(c).ToDouble()); break;
                case "manpower_per_military_factory": leaf = Number(ManpowerPerMilitaryFactory); break;
                // a state's
                case "is_owned_by": leaf = OnState((st, c) => StateOwner(st) == c); break;
                case "is_controlled_by": leaf = OnState((st, c) => StateController(st) == c); break;
                case "is_fully_controlled_by": leaf = OnState((st, c) => FullyControls(c, st)); break;
                case "is_owned_and_controlled_by": leaf = OnState((st, c) => StateOwner(st) == c && StateController(st) == c); break;
                case "is_core_of": leaf = OnState(IsCoreOf); break;
                case "state": leaf = isNumber ? new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(s.Id == (int)number)) : null; break;
                case "is_coastal": leaf = !isBool ? null : new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(IsCoastal(s.Id) == flag)); break;
                case "impassable": leaf = !isBool ? null : new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(Hoi4.Map.Hoi4Regions.IsImpassableState(s.Id) == flag)); break;
                case "is_capital": leaf = !isBool ? null : new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(IsCapitalState(s.Id) == flag)); break;
                case "is_in_home_area": leaf = !isBool ? null : new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(InHomeArea(StateOwner(s.Id), s.Id) == flag)); break;
                case "free_building_slots": leaf = FreeSlots(v); break;
                case "has_dynamic_modifier":
                {
                    string name = text ?? (v.Kind == ScriptValueKind.Table ? v.Table.String("modifier") : null);
                    leaf = name == null ? null : new LeafNode(2, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                        YesNo(s.IsState ? StateHasDynamicModifier(s.Id, name) : HasDynamicModifier((ushort)s.Id, name)));
                    break;
                }
                case "is_neighbor_of": leaf = OnCountry((c, o) => Neighbours(c).Contains(Country(o))); break;
                case "is_puppet": leaf = Bool(Hoi4Diplomacy.IsPuppet); break;
                case "is_puppet_of": leaf = OnCountry((c, o) => Hoi4Diplomacy.OverlordOf(c) == o && Hoi4Diplomacy.IsPuppet(c)); break;
                case "has_offensive_war": leaf = Bool(c => Hoi4Diplomacy.HasOffensiveWar(c)); break;
                case "has_defensive_war": leaf = Bool(c => Hoi4Diplomacy.HasDefensiveWar(c)); break;
                case "region": leaf = isNumber && op == "=" ? new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(InRegion(s.Id, (int)number))) : null; break;
                case "command_power": leaf = Number(CommandPowerOf); break;
                case "is_ally_with": leaf = OnCountry(Allied); break;
                case "has_non_aggression_pact_with": leaf = OnCountry(NonAggressionPact); break;
                case "has_wargoal_against": leaf = OnCountry((c, o) => Hoi4Diplomacy.HasWarGoal(c, o)); break;
                case "has_active_resistance": leaf = !isBool ? null : new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) => YesNo(false == flag)); break; // no resistance yet: as its method
                case "is_on_continent": leaf = Text(1, st => OnContinent(st, text)); break;
                case "has_variable":
                    leaf = text == null ? null : new LeafNode(2, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                    {
                        bool? has = TreeHasVariable(s.IsState, s.Id, text);
                        return has == null ? Open : YesNo(has.Value);
                    });
                    break;
                case "has_opinion":
                {
                    // { target = X, value = { op, n } } (value = n: equal)
                    if (v.Kind != ScriptValueKind.Table) break;
                    var target = TriggerRef.Of(v.Table["target"]);
                    var value = v.Table["value"];
                    string cmp = value.Kind == ScriptValueKind.Table ? value.Table[1].String : "=";
                    double n = value.Kind == ScriptValueKind.Table ? value.Table[2].Number() : value.Number();
                    if (!target.Valid || cmp == null || (value.Kind != ScriptValueKind.Table && value.Kind != ScriptValueKind.Number)) break;
                    leaf = new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                    {
                        ushort other = target.Country(in x, s, p);
                        return other == 0 ? Open : YesNo(OpinionHolds((ushort)s.Id, other, cmp, n));
                    });
                    break;
                }
                case "has_equipment":
                {
                    // { infantry_equipment = { ">", 500 } }: every listed type must hold
                    if (v.Kind != ScriptValueKind.Table) break;
                    var names = new List<string>();
                    v.Table.FieldNames(names);
                    if (names.Count == 0) break;
                    var reqs = new (string type, string op, double n)[names.Count];
                    bool ok = true;
                    for (int i = 0; i < names.Count; i++)
                    {
                        var e = v.Table[names[i]];
                        if (e.Kind == ScriptValueKind.Table) reqs[i] = (names[i], e.Table[1].String, e.Table[2].Number());
                        else if (e.Kind == ScriptValueKind.Number) reqs[i] = (names[i], ">=", e.Number());
                        else ok = false;
                    }
                    if (!ok) break;
                    leaf = new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                    {
                        foreach (var q in reqs) if (!EquipmentHolds((ushort)s.Id, q.type, q.op, q.n)) return No;
                        return Yes;
                    });
                    break;
                }
                case "army_manpower_in_state":
                {
                    // { state = 467, amount = { "<", 9600 } } (amount = n: at least)
                    if (v.Kind != ScriptValueKind.Table) break;
                    var sv = v.Table["state"];
                    var amount = v.Table["amount"];
                    if (sv.Kind != ScriptValueKind.Number) break;
                    int st = (int)sv.Number();
                    string cmp = amount.Kind == ScriptValueKind.Table ? amount.Table[1].String ?? ">=" : ">=";
                    double n = amount.Kind == ScriptValueKind.Table ? amount.Table[2].Number() : amount.Number();
                    if (amount.Kind != ScriptValueKind.Table && amount.Kind != ScriptValueKind.Number) break;
                    leaf = new LeafNode(0, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
                        YesNo(Compare(cmp, ArmyManpowerInState((ushort)s.Id, st), n)));
                    break;
                }
                case "has_added_tension_amount": leaf = Number(c => Hoi4.War.Hoi4WorldTension.GeneratedBy(c).ToDouble()); break;
                default:
                    // party popularity: fascism > 0.5
                    if (System.Array.IndexOf(Hoi4Politics.Ideologies, t) >= 0)
                        leaf = Number(c => Hoi4Politics.Popularity(c, t).ToDouble());
                    // a scripted trigger (= yes, or = no: the opposite)
                    else if (isBool && scriptedTriggers.TryGetValue(t, out var scripted))
                        return new ScriptedNode(scripted, !flag);
                    break;
            }
            return leaf ?? (TriggerNode)OpenNode.For(t + (v.Kind == ScriptValueKind.Table ? " { }" : ""));
        }

        // free_building_slots = { building = x size < 1 include_locked = yes }: as the method (building, op, value),
        // which reads the room left (Hoi4Construction.Room) and doesn't look at include_locked
        static LeafNode FreeSlots(ScriptValue v)
        {
            if (v.Kind != ScriptValueKind.Table) return null;
            var b = v.Table;
            string building = b.String("building");
            if (building == null) return null;
            var size = b["size"];
            string op = "=";
            double n = 0;
            if (size.Kind == ScriptValueKind.Table) { op = size.Table[1].String ?? "="; n = size.Table[2].Number(); }
            else if (size.Kind == ScriptValueKind.Number) n = size.Number();
            else if (!size.IsNil) return null;
            return new LeafNode(1, (in TriggerContext x, TriggerScope s, TriggerScope p) =>
            {
                var construction = Hoi4.Construction.Hoi4Construction.Instance;
                return YesNo(Compare(op, construction != null ? construction.Room(s.Id, building) : 0, n));
            });
        }

        // ---- shared with the script methods ----------------------------------------------------------------

        static bool IsCoastal(int state)
        {
            var info = Hoi4.Map.Hoi4StateData.Get(state);
            return info != null && info.Coastal;
        }

        /// <summary>The capital state of the country that owns it.</summary>
        static bool IsCapitalState(int state)
        {
            ushort capital = Hoi4.Map.Hoi4Capitals.Of(Country(StateOwner(state)).Tag);
            return capital != 0 && Hoi4.Map.Hoi4Regions.State(capital) == state;
        }

        static bool IsTag(ushort self, ushort other) => self != 0 && self == other;

        static bool IsOriginalTag(ushort self, ushort other) => self != 0 && Hoi4CivilWars.OriginalOf(self) == other;

        static bool SameGovernment(ushort self, ushort other)
        {
            string ruling = Hoi4Politics.Ruling(self);
            return other != 0 && ruling != null && ruling == Hoi4Politics.Ruling(other);
        }

        static bool HasStateFlag(int state, string flag) => flag != null && stateFlags.TryGetValue(state, out var set) && set.Live(flag);

        static bool HasTech(ushort country, string name)
        {
            var research = Hoi4Research.Instance;
            var tech = research != null ? research.Tech(name) : null;
            return tech != null && research.Known(country, tech.Index);
        }

        /// <summary>exists: owns a province (Existing), unlike country_exists (Exists: owns a state).</summary>
        static bool ExistsNow(ushort country) => Existing().Contains(Country(country));

        static bool AtWar(ushort country) => gameState.Diplomacy != null && gameState.Diplomacy.IsAtWar(country);

        static bool AtWarWith(ushort country, ushort other) => gameState.Diplomacy != null && other != 0 && gameState.Diplomacy.IsAtWar(country, other);

        static bool Capitulated(ushort country) => Hoi4Diplomacy.HasCapitulated(country) || Surrender(country) >= 1;

        static bool IsAI(ushort country)
        {
            var player = StarterKit.Initializer.Instance?.PlayerState;
            return !(player != null && player.HasPlayerCountry && player.PlayerCountryId == country);
        }

        static bool IsCoreOf(int state, ushort country)
        {
            var info = Hoi4.Map.Hoi4StateData.Get(state);
            string tag = Country(country).Tag;
            return info != null && !string.IsNullOrEmpty(tag) && info.Cores.Contains(tag);
        }
    }
}
