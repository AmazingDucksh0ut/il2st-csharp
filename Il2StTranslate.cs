// ============================================================================
// Il2StTranslate.cs
// 路徑:Assets/Scripts/Transpiler/Il2StTranslate.cs
// 說明:翻譯器核心 — 線性 IL 區塊 → ST Statement,以及各指令 emit 處理器。
//       對應 il2st.py 第 12 節 translate_pre_stl / _translate_linear /
//       _emit_out / _emit_set / _emit_rst / _emit_pls / _emit_plf /
//       _emit_mov / _emit_incdec / _emit_zrst / _emit_cmp。
//
// 【移植原則】逐位元組等價。dispatch 順序、各 Statement 文字、scope 與 Python 1:1。
// ============================================================================

using System.Collections.Generic;
using System.Globalization;

namespace PLC.Transpiler
{
    public static partial class Il2St
    {
        /// <summary>翻譯非 STL 部分。對應 translate_pre_stl。</summary>
        public static List<Statement> TranslatePreStl(List<Instr> instrs, Context ctx)
        {
            return TranslateLinear(instrs, ctx, stlStateName: null, inCase: false);
        }

        /// <summary>把一段循序 IL 翻譯成 ST Statement。對應 _translate_linear。</summary>
        public static List<Statement> TranslateLinear(List<Instr> instrs, Context ctx,
                                                      string stlStateName, bool inCase,
                                                      Expr initialAcc = null)
        {
            var outList = new List<Statement>();
            var sim = new StackSim(ctx);
            if (initialAcc != null)
                sim.Acc = initialAcc;

            foreach (var instr in instrs)
            {
                string op = instr.Op;
                List<string> args = instr.Args;

                try
                {
                    var cmpSplit = SplitCmpOp(op);

                    if (op == "END")
                    {
                        break;
                    }
                    else if (op == "LD") { RequireArgs(instr, 1); sim.Ld(args[0]); }
                    else if (op == "LDI") { RequireArgs(instr, 1); sim.Ldi(args[0]); }
                    else if (op == "AND") { RequireArgs(instr, 1); sim.And_(args[0]); }
                    else if (op == "ANI") { RequireArgs(instr, 1); sim.Ani(args[0]); }
                    else if (op == "OR") { RequireArgs(instr, 1); sim.Or_(args[0]); }
                    else if (op == "ORI") { RequireArgs(instr, 1); sim.Ori(args[0]); }
                    else if (op == "LDP") { RequireArgs(instr, 1); sim.Ldp(args[0]); }
                    else if (op == "LDF") { RequireArgs(instr, 1); sim.Ldf(args[0]); }
                    else if (op == "ANDP") { RequireArgs(instr, 1); sim.Andp(args[0]); }
                    else if (op == "ANDF") { RequireArgs(instr, 1); sim.Andf(args[0]); }
                    else if (op == "ORP") { RequireArgs(instr, 1); sim.Orp(args[0]); }
                    else if (op == "ORF") { RequireArgs(instr, 1); sim.Orf(args[0]); }
                    else if (cmpSplit != null)
                    {
                        string baseOp = cmpSplit.Value.Base;
                        string cmp = cmpSplit.Value.Op;
                        RequireArgs(instr, 2);
                        if (baseOp == "LD") sim.LdCmp(cmp, args[0], args[1]);
                        else if (baseOp == "AND") sim.AndCmp(cmp, args[0], args[1]);
                        else if (baseOp == "OR") sim.OrCmp(cmp, args[0], args[1]);
                    }
                    else if (op == "ANB") { sim.Anb(); }
                    else if (op == "ORB") { sim.Orb(); }
                    else if (op == "MPS") { sim.Mps(); }
                    else if (op == "MRD") { sim.Mrd(); }
                    else if (op == "MPP") { sim.Mpp(); }

                    else if (op == "OUT") { EmitOut(instr, sim, ctx, outList); }
                    else if (op == "SET") { EmitSet(instr, sim, ctx, outList, stlStateName, inCase); }
                    else if (op == "RST") { EmitRst(instr, sim, ctx, outList); }
                    else if (op == "PLS") { EmitPls(instr, sim, ctx, outList); }
                    else if (op == "PLF") { EmitPlf(instr, sim, ctx, outList); }
                    else if (op == "MOV") { EmitMov(instr, sim, ctx, outList); }
                    else if (op == "INC" || op == "INCP") { EmitIncDec(instr, sim, ctx, outList, +1, pulse: op == "INCP"); }
                    else if (op == "DEC" || op == "DECP") { EmitIncDec(instr, sim, ctx, outList, -1, pulse: op == "DECP"); }
                    else if (op == "ZRST") { EmitZrst(instr, sim, ctx, outList); }
                    else if (op == "CMP") { EmitCmp(instr, sim, ctx, outList); }
                    else
                    {
                        throw new UnknownInstructionError($"Unhandled op {op}");
                    }
                }
                catch (Il2StError e)
                {
                    throw new Il2StError(
                        $"Row {instr.LineNo} (step {instr.Step}, op {op}): {e.Message}");
                }
            }

            return outList;
        }

        private static void RequireArgs(Instr instr, int n)
        {
            if (instr.Args.Count < n)
                throw new Il2StError($"{instr.Op} requires {n} operand(s), got {ReprRow(instr.Args)}");
        }

        /// <summary>取得目前累加器條件作為 ST 運算式字串。對應 _cond_str。</summary>
        private static string CondStr(StackSim sim)
        {
            if (sim.Acc == null) return "TRUE";
            return sim.Acc.ToString();
        }

        // ---- OUT ----------------------------------------------------------

        private static void EmitOut(Instr instr, StackSim sim, Context ctx, List<Statement> outList)
        {
            if (instr.Args.Count == 0)
                throw new Il2StError("OUT requires at least 1 operand");

            string target = instr.Args[0];
            var (prefix, idx, _) = ParseOperand(target);
            string cond = CondStr(sim);
            Expr condExpr = sim.Acc != null ? sim.Acc : new Const(true);

            if (prefix == "Y")
            {
                ctx.YUsed.Add(idx);
                string name = SafeVarName(XyCanonicalName("Y", idx));
                outList.Add(new Statement("ASSIGN", $"{name} := {cond};",
                    scope: "decode", targetVar: name, condExpr: condExpr));
                ctx.BoolOutTargets.Add(name);
            }
            else if (prefix == "M")
            {
                ctx.MUsed.Add(idx);
                string name = SafeVarName($"m{idx}");
                outList.Add(new Statement("ASSIGN", $"{name} := {cond};",
                    scope: "decode", targetVar: name, condExpr: condExpr));
                ctx.BoolOutTargets.Add(name);
            }
            else if (prefix == "T")
            {
                if (instr.Args.Count < 2)
                    throw new Il2StError($"OUT Tn requires a K or D operand (got: {ReprRow(instr.Args)})");
                bool firstTime = !ctx.TimerPhEmitted.Contains(idx);
                ctx.TimerUsed.Add(idx);
                string ptArg = instr.Args[1];
                string ptStr;
                if (ptArg.ToUpperInvariant().StartsWith("K"))
                {
                    int k = int.Parse(ptArg.Substring(1), CultureInfo.InvariantCulture);
                    ptStr = KToTimeLiteral(k);
                }
                else if (ptArg.ToUpperInvariant().StartsWith("D"))
                {
                    int didx = int.Parse(ptArg.Substring(1), CultureInfo.InvariantCulture);
                    ptStr = SafeVarName($"d{didx}");
                }
                else
                {
                    throw new Il2StError($"Unrecognised timer PT operand: {ptArg}");
                }
                DictListAdd(ctx.TimerCalls, idx, (cond, ptStr));
                if (firstTime)
                {
                    ctx.TimerPhEmitted.Add(idx);
                    if (!ctx.TimerFirstUse.ContainsKey(idx)) ctx.TimerFirstUse[idx] = cond;
                    outList.Add(new Statement("TIMER", $"__TON__{idx}__", scope: "always"));
                }
            }
            else if (prefix == "C")
            {
                if (instr.Args.Count < 2)
                    throw new Il2StError($"OUT Cn requires K operand (got: {ReprRow(instr.Args)})");
                bool firstTime = !ctx.CounterPhEmitted.Contains(idx);
                ctx.CounterUsed.Add(idx);
                string pvArg = instr.Args[1];
                if (!pvArg.ToUpperInvariant().StartsWith("K"))
                    throw new Il2StError($"OUT Cn PV must be Kxx, got {pvArg}");
                int pv = int.Parse(pvArg.Substring(1), CultureInfo.InvariantCulture);
                ctx.CounterPv[idx] = pv;
                DictListAdd(ctx.CounterCalls, idx, (cond, pv));
                if (firstTime)
                {
                    ctx.CounterPhEmitted.Add(idx);
                    outList.Add(new Statement("COUNTER", $"__CTU__{idx}__", scope: "always"));
                }
            }
            else if (prefix == "S")
            {
                ctx.SUsed.Add(idx);
                string name = SafeVarName($"s{idx}");
                outList.Add(new Statement("ASSIGN", $"{name} := {cond};"));
            }
            else
            {
                throw new Il2StError($"OUT target {ReprStr(target)} not supported (prefix {prefix})");
            }
        }

        // ---- SET / RST ----------------------------------------------------

        // stlStateName / inCase 沿用 Python 簽章(本體未引用,保留以對齊原始碼)。
        private static void EmitSet(Instr instr, StackSim sim, Context ctx,
                                    List<Statement> outList, string stlStateName, bool inCase)
        {
            string target = instr.Args[0];
            var (prefix, idx, _) = ParseOperand(target);
            string cond = CondStr(sim);

            if (prefix == "S")
            {
                ctx.SUsed.Add(idx);
                outList.Add(new Statement("STL_TRANS", $"__SET_S__{idx}__ COND={cond}", scope: "arm"));
                return;
            }

            string name;
            if (prefix == "Y") { ctx.YUsed.Add(idx); name = SafeVarName(XyCanonicalName("Y", idx)); }
            else if (prefix == "M") { ctx.MUsed.Add(idx); name = SafeVarName($"m{idx}"); }
            else throw new Il2StError($"SET on {ReprStr(target)} not supported");

            ctx.BoolLatched.Add(name);
            outList.Add(new Statement("IF_TRUE",
                $"IF {cond} THEN\n  {name} := TRUE;\nEND_IF;", scope: "arm"));
        }

        private static void EmitRst(Instr instr, StackSim sim, Context ctx, List<Statement> outList)
        {
            string target = instr.Args[0];
            var (prefix, idx, _) = ParseOperand(target);
            string cond = CondStr(sim);

            if (prefix == "C")
            {
                ctx.CounterUsed.Add(idx);
                DictListAdd(ctx.CounterResetConds, idx, cond);
                outList.Add(new Statement("COUNTER_RST", $"__CTU_RST__{idx}__ COND={cond}", scope: "always"));
                return;
            }

            if (prefix == "T")
            {
                ctx.TimerUsed.Add(idx);
                DictListAdd(ctx.TimerResetConds, idx, cond);
                outList.Add(new Statement("TIMER_RST", $"__TON_RST__{idx}__ COND={cond}", scope: "always"));
                return;
            }

            if (prefix == "S")
            {
                ctx.SUsed.Add(idx);
                outList.Add(new Statement("STL_TRANS", $"__RST_S__{idx}__ COND={cond}", scope: "arm"));
                return;
            }

            string name;
            if (prefix == "Y") { ctx.YUsed.Add(idx); name = SafeVarName(XyCanonicalName("Y", idx)); }
            else if (prefix == "M") { ctx.MUsed.Add(idx); name = SafeVarName($"m{idx}"); }
            else throw new Il2StError($"RST on {ReprStr(target)} not supported");

            ctx.BoolLatched.Add(name);
            outList.Add(new Statement("IF_FALSE",
                $"IF {cond} THEN\n  {name} := FALSE;\nEND_IF;", scope: "arm"));
        }

        // ---- PLS / PLF ----------------------------------------------------

        private static void EmitPls(Instr instr, StackSim sim, Context ctx, List<Statement> outList)
        {
            string target = instr.Args[0];
            var (prefix, idx, _) = ParseOperand(target);
            if (prefix != "M") throw new Il2StError($"PLS target must be M, got {target}");
            ctx.MUsed.Add(idx);
            string cond = CondStr(sim);
            string trigName = $"rtrig_m{idx}";
            string mName = SafeVarName($"m{idx}");
            ctx.RtrigForPls[idx] = trigName;
            ctx.BoolLatched.Add(mName);
            outList.Add(new Statement("TRIG",
                $"{trigName}(CLK := {cond});\n{mName} := {trigName}.Q;", scope: "always"));
        }

        private static void EmitPlf(Instr instr, StackSim sim, Context ctx, List<Statement> outList)
        {
            string target = instr.Args[0];
            var (prefix, idx, _) = ParseOperand(target);
            if (prefix != "M") throw new Il2StError($"PLF target must be M, got {target}");
            ctx.MUsed.Add(idx);
            string cond = CondStr(sim);
            string trigName = $"ftrig_m{idx}";
            string mName = SafeVarName($"m{idx}");
            ctx.FtrigForPlf[idx] = trigName;
            ctx.BoolLatched.Add(mName);
            outList.Add(new Statement("TRIG",
                $"{trigName}(CLK := {cond});\n{mName} := {trigName}.Q;", scope: "always"));
        }

        // ---- Data 指令 ----------------------------------------------------

        private static void EmitMov(Instr instr, StackSim sim, Context ctx, List<Statement> outList)
        {
            if (instr.Args.Count < 2)
                throw new Il2StError($"MOV requires 2 operands (src, dst), got {ReprRow(instr.Args)}");
            string srcRaw = instr.Args[0], dstRaw = instr.Args[1];
            if (!dstRaw.ToUpperInvariant().StartsWith("D"))
                throw new Il2StError($"MOV destination must be D, got {dstRaw}");
            int didx = int.Parse(dstRaw.Substring(1), CultureInfo.InvariantCulture);
            string dst = SafeVarName($"d{didx}");
            string cond = CondStr(sim);

            // ---- TIME 型目的地(D 當計時器 PT)----
            if (ctx.DPtUsed.Contains(didx))
            {
                if (srcRaw.ToUpperInvariant().StartsWith("K"))
                {
                    int k = int.Parse(srcRaw.Substring(1), CultureInfo.InvariantCulture);
                    int ms = k * K_PER_TICK_MS;
                    string timeLit = $"T#{ms}ms";
                    outList.Add(new Statement("MOV", $"IF {cond} THEN\n  {dst} := {timeLit};\nEND_IF;"));
                    return;
                }
                if (srcRaw.ToUpperInvariant().StartsWith("D"))
                {
                    int si = int.Parse(srcRaw.Substring(1), CultureInfo.InvariantCulture);
                    if (!ctx.DPtUsed.Contains(si))
                        throw new Il2StError(
                            $"MOV D{si} -> D{didx}: source must also be a TIME-typed D " +
                            $"(timer PT), but D{si} is INT. Consider rewriting the IL.");
                    string sname = SafeVarName($"d{si}");
                    outList.Add(new Statement("MOV", $"IF {cond} THEN\n  {dst} := {sname};\nEND_IF;"));
                    return;
                }
                throw new Il2StError($"MOV source must be K or D, got {srcRaw}");
            }

            // ---- INT 型目的地(一般資料暫存器)----
            ctx.DUsed.Add(didx);
            string src;
            if (srcRaw.ToUpperInvariant().StartsWith("K"))
            {
                src = int.Parse(srcRaw.Substring(1), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            }
            else if (srcRaw.ToUpperInvariant().StartsWith("D"))
            {
                int si = int.Parse(srcRaw.Substring(1), CultureInfo.InvariantCulture);
                if (ctx.DPtUsed.Contains(si))
                    throw new Il2StError($"MOV D{si} (TIME) -> D{didx} (INT): cannot mix types");
                ctx.DUsed.Add(si);
                src = SafeVarName($"d{si}");
            }
            else
            {
                throw new Il2StError($"MOV source must be K or D, got {srcRaw}");
            }
            outList.Add(new Statement("MOV", $"IF {cond} THEN\n  {dst} := {src};\nEND_IF;"));
        }

        private static void EmitIncDec(Instr instr, StackSim sim, Context ctx,
                                       List<Statement> outList, int delta, bool pulse)
        {
            if (instr.Args.Count == 0)
                throw new Il2StError("INC/DEC requires 1 operand");
            string target = instr.Args[0];
            if (!target.ToUpperInvariant().StartsWith("D"))
                throw new Il2StError($"INC/DEC target must be D, got {target}");
            int didx = int.Parse(target.Substring(1), CultureInfo.InvariantCulture);
            if (ctx.DPtUsed.Contains(didx))
                throw new Il2StError(
                    $"INC/DEC D{didx}: D{didx} is used as a timer PT (TIME-typed); " +
                    $"incrementing TIME is not supported.");
            ctx.DUsed.Add(didx);
            string dname = SafeVarName($"d{didx}");
            string cond = CondStr(sim);
            string opLabel = pulse
                ? (delta > 0 ? "INCP" : "DECP")
                : (delta > 0 ? "INC" : "DEC");
            string sign = delta > 0 ? "+" : "-";
            if (pulse)
            {
                string trigName = $"rtrig_{opLabel.ToLowerInvariant()}_d{didx}";
                ctx.RtrigForPls[1000 + (delta > 0 ? didx : -didx - 1)] = trigName;
                outList.Add(new Statement(opLabel,
                    $"{trigName}(CLK := {cond});\n" +
                    $"IF {trigName}.Q THEN\n" +
                    $"  {dname} := {dname} {sign} 1;\nEND_IF;"));
            }
            else
            {
                outList.Add(new Statement(opLabel,
                    $"IF {cond} THEN\n" +
                    $"  {dname} := {dname} {sign} 1;\nEND_IF;"));
            }
        }

        private static void EmitZrst(Instr instr, StackSim sim, Context ctx, List<Statement> outList)
        {
            if (instr.Args.Count < 2)
                throw new Il2StError("ZRST requires 2 operands");
            string a = instr.Args[0], b = instr.Args[1];
            string aPfx = a.Substring(0, 1).ToUpperInvariant();
            string bPfx = b.Substring(0, 1).ToUpperInvariant();
            if (aPfx != bPfx)
                throw new Il2StError($"ZRST endpoints must share prefix, got {a},{b}");
            if (aPfx != "D" && aPfx != "Y" && aPfx != "M" && aPfx != "S")
                throw new Il2StError($"ZRST only supports D/Y/M/S, got {aPfx}");

            int lo, hi;
            if (aPfx == "Y")
            {
                lo = ParseXyOctal("Y", a.Substring(1), a);
                hi = ParseXyOctal("Y", b.Substring(1), b);
            }
            else
            {
                lo = int.Parse(a.Substring(1), CultureInfo.InvariantCulture);
                hi = int.Parse(b.Substring(1), CultureInfo.InvariantCulture);
            }
            if (hi < lo) { int tmp = lo; lo = hi; hi = tmp; }
            string cond = CondStr(sim);

            if (aPfx == "D")
            {
                var lines = new List<string> { $"IF {cond} THEN" };
                for (int di = lo; di <= hi; di++)
                {
                    string dn = SafeVarName($"d{di}");
                    if (ctx.DPtUsed.Contains(di)) lines.Add($"  {dn} := T#0ms;");
                    else { ctx.DUsed.Add(di); lines.Add($"  {dn} := 0;"); }
                }
                lines.Add("END_IF;");
                outList.Add(new Statement("ZRST", string.Join("\n", lines)));
                return;
            }

            if (aPfx == "Y")
            {
                var lines = new List<string> { $"IF {cond} THEN" };
                for (int yi = lo; yi <= hi; yi++)
                {
                    ctx.YUsed.Add(yi);
                    string yn = SafeVarName(XyCanonicalName("Y", yi));
                    lines.Add($"  {yn} := FALSE;");
                }
                lines.Add("END_IF;");
                outList.Add(new Statement("ZRST", string.Join("\n", lines)));
                return;
            }

            if (aPfx == "M")
            {
                var lines = new List<string> { $"IF {cond} THEN" };
                for (int mi = lo; mi <= hi; mi++)
                {
                    ctx.MUsed.Add(mi);
                    string mn = SafeVarName($"m{mi}");
                    lines.Add($"  {mn} := FALSE;");
                }
                lines.Add("END_IF;");
                outList.Add(new Statement("ZRST", string.Join("\n", lines)));
                return;
            }

            if (aPfx == "S")
            {
                if (ctx.ParallelStl)
                {
                    var lines = new List<string> { $"IF {cond} THEN" };
                    for (int si = lo; si <= hi; si++)
                    {
                        if (ctx.SUsed.Contains(si))
                        {
                            string sn = SafeVarName($"s{si}");
                            lines.Add($"  {sn} := FALSE;");
                        }
                    }
                    lines.Add("END_IF;");
                    if (lines.Count == 2)
                        lines = new List<string> { "(* ZRST S-range with no declared S; no-op *)" };
                    outList.Add(new Statement("ZRST", string.Join("\n", lines)));
                }
                else
                {
                    outList.Add(new Statement("ZRST", $"IF {cond} THEN\n  state := 0;\nEND_IF;"));
                }
                return;
            }
        }

        private static void EmitCmp(Instr instr, StackSim sim, Context ctx, List<Statement> outList)
        {
            if (instr.Args.Count < 3)
                throw new Il2StError("CMP requires 3 operands (s1, s2, dst M)");
            string aRaw = instr.Args[0], bRaw = instr.Args[1], mRaw = instr.Args[2];

            string ToTerm(string t)
            {
                if (t.ToUpperInvariant().StartsWith("K"))
                    return int.Parse(t.Substring(1), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                if (t.ToUpperInvariant().StartsWith("D"))
                {
                    int di = int.Parse(t.Substring(1), CultureInfo.InvariantCulture);
                    if (ctx.DPtUsed.Contains(di))
                        throw new Il2StError($"CMP cannot compare D{di} (TIME-typed) as INT");
                    ctx.DUsed.Add(di);
                    return SafeVarName($"d{di}");
                }
                throw new Il2StError($"CMP operand must be K or D, got {t}");
            }

            string aexp = ToTerm(aRaw);
            string bexp = ToTerm(bRaw);
            if (!mRaw.ToUpperInvariant().StartsWith("M"))
                throw new Il2StError("CMP dest must be Mn");
            int mbase = int.Parse(mRaw.Substring(1), CultureInfo.InvariantCulture);
            ctx.MUsed.Add(mbase);
            ctx.MUsed.Add(mbase + 1);
            ctx.MUsed.Add(mbase + 2);
            string mGt = SafeVarName($"m{mbase}");
            string mEq = SafeVarName($"m{mbase + 1}");
            string mLt = SafeVarName($"m{mbase + 2}");
            string cond = CondStr(sim);
            var lines = new List<string>
            {
                $"IF {cond} THEN",
                $"  {mGt} := {aexp} > {bexp};",
                $"  {mEq} := {aexp} = {bexp};",
                $"  {mLt} := {aexp} < {bexp};",
                "END_IF;"
            };
            outList.Add(new Statement("CMP", string.Join("\n", lines)));
        }
    }
}
