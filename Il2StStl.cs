// ============================================================================
// Il2StStl.cs
// 路徑:Assets/Scripts/Transpiler/Il2StStl.cs
// 說明:STL 步進階梯狀態機翻譯。對應 il2st.py 的:
//         11. pre_scan_stl / 13. STL translation(linear / parallel)/
//         placeholder 後處理 / 計時器計數器 FB 解析。
//
// 【移植原則】逐位元組等價。線性 CASE 模式、並聯 IF+影像表模式、
//   timer/counter 佔位解析的順序與字串輸出與 Python 1:1。
// ============================================================================

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PLC.Transpiler
{
    public static partial class Il2St
    {
        // ---- placeholder 比對用正規表示式 ----
        private static readonly Regex SetSRe = new Regex(@"^__SET_S__(\d+)__ COND=(.+)$");
        private static readonly Regex RstSRe = new Regex(@"^__RST_S__(\d+)__ COND=(.+)$");
        private static readonly Regex CtuRe = new Regex(@"^__CTU__(\d+)__$");
        private static readonly Regex TonRe = new Regex(@"^__TON__(\d+)__$");

        // ------------------------------------------------------------------
        // 11. STL 區塊預掃
        // ------------------------------------------------------------------

        /// <summary>把指令切成 pre-STL 與 STL 區塊。對應 pre_scan_stl。</summary>
        public static (List<Instr> preStl, List<STLBlock> blocks) PreScanStl(List<Instr> instrs, Context ctx)
        {
            var preStl = new List<Instr>();
            var blocks = new List<STLBlock>();
            STLBlock current = null;

            foreach (var instr in instrs)
            {
                // 掃描變數-PT 計時器,不論 STL 巢狀與否。
                if (instr.Op == "OUT" && instr.Args.Count >= 2)
                {
                    string pfx;
                    try
                    {
                        var r = ParseOperand(instr.Args[0]);
                        pfx = r.prefix;
                    }
                    catch
                    {
                        pfx = null;
                    }
                    if (pfx == "T" && instr.Args[1].ToUpperInvariant().StartsWith("D"))
                        ctx.DPtUsed.Add(int.Parse(instr.Args[1].Substring(1), CultureInfo.InvariantCulture));
                }

                if (instr.Op == "STL")
                {
                    if (instr.Args.Count == 0)
                        throw new Il2StError($"Row {instr.LineNo}: STL with no operand");
                    var (_, sidx, _) = ParseOperand(instr.Args[0]);
                    current = new STLBlock(sidx, new List<Instr>(), new List<int>());
                    blocks.Add(current);
                    continue;
                }
                if (instr.Op == "RET")
                {
                    current = null;
                    continue;
                }
                if (current == null)
                {
                    preStl.Add(instr);
                }
                else
                {
                    current.Instrs.Add(instr);
                    if (instr.Op == "SET" && instr.Args.Count > 0)
                    {
                        string pfx;
                        int sidx;
                        try
                        {
                            var r = ParseOperand(instr.Args[0]);
                            pfx = r.prefix;
                            sidx = r.index;
                        }
                        catch
                        {
                            continue;
                        }
                        if (pfx == "S")
                            current.SetsInBlock.Add(sidx);
                    }
                }
            }

            // 並聯分歧偵測:任一區塊 SET >= 2 個相異 S。
            foreach (var b in blocks)
            {
                if (b.SetsInBlock.Distinct().Count() >= 2)
                {
                    ctx.ParallelStl = true;
                    break;
                }
            }

            // 預先填入每一個作為 STL 狀態或 SET/RST/OUT 目標的 S。
            foreach (var instr in instrs)
            {
                if ((instr.Op == "STL" || instr.Op == "SET" || instr.Op == "RST" || instr.Op == "OUT")
                    && instr.Args.Count > 0)
                {
                    string pfx;
                    int sidx;
                    try
                    {
                        var r = ParseOperand(instr.Args[0]);
                        pfx = r.prefix;
                        sidx = r.index;
                    }
                    catch
                    {
                        continue;
                    }
                    if (pfx == "S")
                        ctx.SUsed.Add(sidx);
                }
            }

            return (preStl, blocks);
        }

        // ------------------------------------------------------------------
        // 13. STL 翻譯
        // ------------------------------------------------------------------

        /// <summary>翻譯 STL 區塊。線性或並聯雙模式。對應 translate_stl。</summary>
        public static List<Statement> TranslateStl(List<STLBlock> blocks, Context ctx)
        {
            if (blocks.Count == 0)
                return new List<Statement>();
            if (ctx.ParallelStl)
                return TranslateStlParallel(blocks, ctx);
            return TranslateStlLinear(blocks, ctx);
        }

        /// <summary>線性 STL → state:INT 驅動的 CASE,OUT 用解碼器樣式。對應 _translate_stl_linear。</summary>
        private static List<Statement> TranslateStlLinear(List<STLBlock> blocks, Context ctx)
        {
            var stateOrder = new List<int>();
            foreach (var b in blocks)
                if (!stateOrder.Contains(b.StateIndex))
                    stateOrder.Add(b.StateIndex);
            var stateToIdx = new Dictionary<int, int>();
            for (int i = 0; i < stateOrder.Count; i++)
                stateToIdx[stateOrder[i]] = i + 1;
            ctx.LinearStateMap = stateToIdx;
            ctx.LinearStateUsed = true;

            var outList = new List<Statement>();

            // 1. 狀態解碼器:s_n := (state = N)
            foreach (int sidx in stateOrder)
            {
                int n = stateToIdx[sidx];
                ctx.SUsed.Add(sidx);
                string sname = SafeVarName($"s{sidx}");
                outList.Add(new Statement("ASSIGN", $"{sname} := (state = {n});"));
            }

            // 2. 翻譯每個區塊
            var decodeOrder = new List<string>();
            var decodeCollected = new Dictionary<string, List<string>>();
            var alwaysStmts = new List<Statement>();
            var armStmts = new List<(int n, List<Statement> stmts)>();

            foreach (var b in blocks)
            {
                ctx.SUsed.Add(b.StateIndex);
                string sname = SafeVarName($"s{b.StateIndex}");
                Expr seed = new Var(sname);
                var raw = TranslateLinear(b.Instrs, ctx,
                    stlStateName: null, inCase: true, initialAcc: seed);

                var patched = new List<Statement>();
                foreach (var s in raw)
                {
                    var ps = PostprocessStmt(s, ctx, stateToIdx);
                    if (ps != null) patched.Add(ps);
                }

                var blockArm = new List<Statement>();
                foreach (var s in patched)
                {
                    if (s.Scope == "decode")
                        DecodeAdd(decodeOrder, decodeCollected, s.TargetVar, s.CondExpr.ToString());
                    else if (s.Scope == "always")
                        alwaysStmts.Add(s);
                    else
                        blockArm.Add(s);
                }
                armStmts.Add((stateToIdx[b.StateIndex], blockArm));
            }

            // 3. 解碼器輸出行(OUT Y/M → 單一 OR 融合指派)
            foreach (string target in decodeOrder)
            {
                var conds = decodeCollected[target];
                string expr = conds.Count == 1
                    ? conds[0]
                    : string.Join(" OR ", conds.Select(c => $"({c})"));
                outList.Add(new Statement("DECODE", $"{target} := {expr};"));
            }

            // 4. always 敘述
            foreach (var s in alwaysStmts)
                outList.Add(s);

            // 5. CASE
            var caseLines = new List<string> { "CASE state OF" };
            bool anyArmBody = false;
            foreach (var (n, stmts) in armStmts)
            {
                if (stmts.Count == 0) continue;
                anyArmBody = true;
                caseLines.Add($"  {n}:");
                foreach (var s in stmts)
                    foreach (var ln in SplitLines(s.Text))
                        caseLines.Add($"    {ln}");
            }
            caseLines.Add("END_CASE;");
            if (anyArmBody)
                outList.Add(new Statement("CASE", string.Join("\n", caseLines)));

            return outList;
        }

        /// <summary>並聯 STL → 每 S 一 BOOL;IF s_n THEN … END_IF;。對應 _translate_stl_parallel。</summary>
        private static List<Statement> TranslateStlParallel(List<STLBlock> blocks, Context ctx)
        {
            var outList = new List<Statement>();
            var decodeOrder = new List<string>();
            var decodeCollected = new Dictionary<string, List<string>>();
            var alwaysStmts = new List<Statement>();
            var ifBlocks = new List<(string self, List<Statement> body, List<string> tConds)>();

            foreach (var b in blocks)
            {
                ctx.SUsed.Add(b.StateIndex);
                string sSelf = SafeVarName($"s{b.StateIndex}");
                Expr seed = new Var(sSelf);
                var raw = TranslateLinear(b.Instrs, ctx,
                    stlStateName: sSelf, inCase: false, initialAcc: seed);

                var transitionConds = new List<string>();
                var patched = new List<Statement>();
                foreach (var s in raw)
                {
                    var mSet = SetSRe.Match(s.Text);
                    if (mSet.Success)
                    {
                        int sidx = int.Parse(mSet.Groups[1].Value, CultureInfo.InvariantCulture);
                        string cond = mSet.Groups[2].Value;
                        string sTarget = SafeVarName($"s{sidx}");
                        if (sTarget != sSelf)
                            transitionConds.Add(cond);
                        patched.Add(new Statement("STL_TRANS",
                            $"IF {cond} THEN\n  {sTarget}_next := TRUE;\nEND_IF;", scope: "arm"));
                        continue;
                    }
                    var mRst = RstSRe.Match(s.Text);
                    if (mRst.Success)
                    {
                        int sidx = int.Parse(mRst.Groups[1].Value, CultureInfo.InvariantCulture);
                        string cond = mRst.Groups[2].Value;
                        string sTarget = SafeVarName($"s{sidx}");
                        if (sTarget == sSelf)
                            transitionConds.Add(cond);
                        else
                            patched.Add(new Statement("STL_TRANS",
                                $"IF {cond} THEN\n  {sTarget}_next := FALSE;\nEND_IF;", scope: "arm"));
                        continue;
                    }
                    var ps = PostprocessStmt(s, ctx, stateMap: null);
                    if (ps != null) patched.Add(ps);
                }

                var armBody = new List<Statement>();
                foreach (var s in patched)
                {
                    if (s.Scope == "decode")
                        DecodeAdd(decodeOrder, decodeCollected, s.TargetVar, s.CondExpr.ToString());
                    else if (s.Scope == "always")
                        alwaysStmts.Add(s);
                    else
                        armBody.Add(s);
                }
                ifBlocks.Add((sSelf, armBody, transitionConds));
            }

            // 解碼器輸出
            foreach (string target in decodeOrder)
            {
                var conds = decodeCollected[target];
                string expr = conds.Count == 1
                    ? conds[0]
                    : string.Join(" OR ", conds.Select(c => $"({c})"));
                outList.Add(new Statement("DECODE", $"{target} := {expr};"));
            }

            foreach (var s in alwaysStmts)
                outList.Add(s);

            foreach (var (sSelf, body, tConds) in ifBlocks)
            {
                if (body.Count == 0 && tConds.Count == 0)
                    continue;
                var blockLines = new List<string> { $"IF {sSelf} THEN" };
                foreach (var stmt in body)
                    foreach (var ln in SplitLines(stmt.Text))
                        blockLines.Add($"  {ln}");
                // 合併的自我去能
                if (tConds.Count > 0)
                {
                    var uniq = new List<string>();
                    foreach (var c in tConds)
                        if (!uniq.Contains(c))
                            uniq.Add(c);
                    string transOr = uniq.Count == 1
                        ? uniq[0]
                        : string.Join(" OR ", uniq.Select(c => $"({c})"));
                    blockLines.Add($"  IF {transOr} THEN");
                    blockLines.Add($"    {sSelf}_next := FALSE;");
                    blockLines.Add("  END_IF;");
                }
                blockLines.Add("END_IF;");
                outList.Add(new Statement("STL_BLOCK", string.Join("\n", blockLines)));
            }

            return outList;
        }

        /// <summary>OrderedDict 風格的 decode 收集(保留插入順序)。</summary>
        private static void DecodeAdd(List<string> order, Dictionary<string, List<string>> map,
                                      string target, string cond)
        {
            if (!map.TryGetValue(target, out var l))
            {
                l = new List<string>();
                map[target] = l;
                order.Add(target);
            }
            l.Add(cond);
        }

        /// <summary>替換先前插入的 placeholder。回傳 null 表示應丟棄該敘述。對應 _postprocess_stmt。</summary>
        private static Statement PostprocessStmt(Statement stmt, Context ctx, Dictionary<int, int> stateMap)
        {
            string t = stmt.Text;

            var mSet = SetSRe.Match(t);
            if (mSet.Success)
            {
                int sidx = int.Parse(mSet.Groups[1].Value, CultureInfo.InvariantCulture);
                string cond = mSet.Groups[2].Value;
                if (stateMap != null && stateMap.ContainsKey(sidx))
                    return new Statement("STL_TRANS",
                        $"IF {cond} THEN\n  state := {stateMap[sidx]};\nEND_IF;", scope: "arm");
                string sname = SafeVarName($"s{sidx}");
                if (ctx.ParallelStl) sname = $"{sname}_next";
                return new Statement("STL_TRANS",
                    $"IF {cond} THEN\n  {sname} := TRUE;\nEND_IF;", scope: "arm");
            }

            var mRst = RstSRe.Match(t);
            if (mRst.Success)
            {
                int sidx = int.Parse(mRst.Groups[1].Value, CultureInfo.InvariantCulture);
                string cond = mRst.Groups[2].Value;
                if (stateMap != null && stateMap.ContainsKey(sidx))
                    return new Statement("STL_TRANS",
                        $"IF {cond} THEN\n  state := 0;\nEND_IF;", scope: "arm");
                string sname = SafeVarName($"s{sidx}");
                if (ctx.ParallelStl) sname = $"{sname}_next";
                return new Statement("STL_TRANS",
                    $"IF {cond} THEN\n  {sname} := FALSE;\nEND_IF;", scope: "arm");
            }

            if (CtuRe.IsMatch(t))
                return stmt; // 留待 assemble 後解析

            if (t.StartsWith("__CTU_RST__"))
                return null;

            if (TonRe.IsMatch(t))
                return stmt; // 留待 assemble 後解析(跨所有區塊才知完整 call list)

            if (t.StartsWith("__TON_RST__"))
                return null;

            return stmt;
        }

        /// <summary>最終把殘留的 __TON__N__ placeholder 換成合併後的 TON FB call。對應 _resolve_timer_placeholders。</summary>
        private static List<Statement> ResolveTimerPlaceholders(List<Statement> stmts, Context ctx)
        {
            var outList = new List<Statement>();
            foreach (var s in stmts)
            {
                var m = TonRe.Match(s.Text.Trim());
                if (m.Success)
                    outList.Add(EmitTonCall(ctx, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
                else
                    outList.Add(s);
            }
            return outList;
        }

        /// <summary>輸出 TON FB call(處理跨步多 PT、RST 折入 IN)。對應 _emit_ton_call。</summary>
        private static Statement EmitTonCall(Context ctx, int tidx)
        {
            string tname = SafeVarName($"t{tidx}");
            var calls = DictListGet(ctx.TimerCalls, tidx);
            var rsts = DictListGet(ctx.TimerResetConds, tidx);

            string FoldReset(string inExpr)
            {
                if (rsts.Count == 0) return inExpr;
                string joined = string.Join(" OR ", rsts.Select(r => $"({r})"));
                return $"({inExpr}) AND NOT ({joined})";
            }

            if (calls.Count == 0)
                return new Statement("TIMER", $"{tname}(IN := FALSE, PT := T#0ms);", scope: "always");

            var distinctPts = calls.Select(c => c.pt).Distinct().ToList();

            if (calls.Count == 1)
            {
                var (cond, pt) = calls[0];
                return new Statement("TIMER",
                    $"{tname}(IN := {FoldReset(cond)}, PT := {pt});", scope: "always");
            }

            string orIn = string.Join(" OR ", calls.Select(c => $"({c.cond})"));

            if (distinctPts.Count == 1)
            {
                string pt = distinctPts[0];
                return new Statement("TIMER",
                    $"{tname}(IN := {FoldReset(orIn)}, PT := {pt});", scope: "always");
            }

            string ptVar = $"{tname}_pt";
            ctx.TimerPtVars.Add(ptVar);
            var lines = new List<string>();
            bool first = true;
            foreach (var (cond, pt) in calls)
            {
                string kw = first ? "IF" : "ELSIF";
                lines.Add($"{kw} {cond} THEN");
                lines.Add($"  {ptVar} := {pt};");
                first = false;
            }
            lines.Add("END_IF;");
            lines.Add($"{tname}(IN := {FoldReset(orIn)}, PT := {ptVar});");
            return new Statement("TIMER", string.Join("\n", lines), scope: "always");
        }

        /// <summary>輸出 CTU FB call,合併多次 OUT Cn(CU = OR)。對應 _emit_ctu_call。</summary>
        private static Statement EmitCtuCall(Context ctx, int cidx)
        {
            string cname = SafeVarName($"c{cidx}");
            var calls = DictListGet(ctx.CounterCalls, cidx);
            var rsts = DictListGet(ctx.CounterResetConds, cidx);
            string rstr;
            if (rsts.Count > 0)
                rstr = rsts.Count == 1 ? rsts[0] : string.Join(" OR ", rsts.Select(r => $"({r})"));
            else
                rstr = "FALSE";

            if (calls.Count == 0)
            {
                int pv0 = ctx.CounterPv.TryGetValue(cidx, out int v) ? v : 0;
                return new Statement("COUNTER",
                    $"{cname}(CU := FALSE, R := {rstr}, PV := {pv0});", scope: "always");
            }

            var pvs = calls.Select(c => c.pv).Distinct().ToList();
            int pv = pvs[0];
            string cu = calls.Count == 1
                ? calls[0].cond
                : string.Join(" OR ", calls.Select(c => $"({c.cond})"));
            string note = "";
            if (pvs.Count > 1)
                note = $"  (* il2st: C{cidx} declared with differing PV [{string.Join(", ", pvs)}]; using {pv} *)";
            return new Statement("COUNTER",
                $"{cname}(CU := {cu}, R := {rstr}, PV := {pv});{note}", scope: "always");
        }

        private static List<Statement> ResolveCounterPlaceholders(List<Statement> stmts, Context ctx)
        {
            var outList = new List<Statement>();
            foreach (var s in stmts)
            {
                var m = CtuRe.Match(s.Text.Trim());
                if (m.Success)
                    outList.Add(EmitCtuCall(ctx, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)));
                else
                    outList.Add(s);
            }
            return outList;
        }
    }
}
