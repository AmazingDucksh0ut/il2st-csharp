// ============================================================================
// Il2StAssemble.cs
// 路徑:Assets/Scripts/Transpiler/Il2StAssemble.cs
// 說明:VAR 區塊組裝、特殊繼電器合成、最終 .st 文字組裝、lint、啟動互鎖檢查。
//       對應 il2st.py 的:
//         14. build_var_blocks / 15. emit_special_relay_init /
//         16. assemble / 17. lint / 18. _check_startup_interlock。
//
// 【移植原則】逐位元組等價。位址數字、VAR 分區順序、PROGRAM/CONFIG 骨架、
//   lint 警告(含中文啟動互鎖提示)與 Python 1:1。
// ============================================================================

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PLC.Transpiler
{
    public static partial class Il2St
    {
        // ------------------------------------------------------------------
        // 14. 變數宣告區塊組裝
        // ------------------------------------------------------------------

        /// <summary>組出 ST 的 VAR 區塊。located 與 FB 分開。對應 build_var_blocks。</summary>
        public static string BuildVarBlocks(Context ctx)
        {
            var blocks = new List<string>();

            // ---- Located bools ----
            var locatedLines = new List<string>();

            foreach (int i in ctx.XUsed.OrderBy(v => v))
            {
                if (i > 15)
                    throw new Il2StError(
                        $"X bit-index {i} out of range. il2st maps X0..X17 (octal) " +
                        $"to %QX0.0..%QX1.7; higher addresses are not supported.");
                string n = SafeVarName(XyCanonicalName("X", i));
                string addr = $"%QX{i / 8}.{i % 8}";
                locatedLines.Add($"{n} AT {addr} : BOOL;");
            }

            foreach (int i in ctx.YUsed.OrderBy(v => v))
            {
                if (i > 15)
                    throw new Il2StError(
                        $"Y bit-index {i} out of range. il2st maps Y0..Y17 (octal) " +
                        $"to %QX2.0..%QX3.7; higher addresses are not supported.");
                string n = SafeVarName(XyCanonicalName("Y", i));
                string addr = $"%QX{2 + (i / 8)}.{i % 8}";
                locatedLines.Add($"{n} AT {addr} : BOOL;");
            }

            foreach (int i in ctx.MUsed.OrderBy(v => v))
            {
                string n = SafeVarName($"m{i}");
                int b = ADDR_M_BASE + i / 8;
                if (b > ADDR_M_MAX_BYTE)
                    throw new Il2StError(
                        $"M{i} -> byte {b} exceeds the M zone " +
                        $"(%QX{ADDR_M_BASE}..%QX{ADDR_M_MAX_BYTE}). Too many M points; " +
                        $"the S zone begins at %QX{ADDR_S_BASE}.");
                locatedLines.Add($"{n} AT %QX{b}.{i % 8} : BOOL;");
            }

            // S 作 BOOL(僅並聯 STL 模式;線性模式 S 鏡像 "state = N")。
            foreach (int i in ctx.SUsed.OrderBy(v => v))
            {
                string n = SafeVarName($"s{i}");
                int b = ADDR_S_BASE + i / 8;
                if (b > ADDR_S_MAX_BYTE)
                    throw new Il2StError(
                        $"S{i} -> byte {b} exceeds the S zone " +
                        $"(%QX{ADDR_S_BASE}..%QX{ADDR_S_MAX_BYTE}).");
                locatedLines.Add($"{n} AT %QX{b}.{i % 8} : BOOL;");
            }

            // 特殊繼電器宣告(置於 S 區之上)
            if (ctx.UseSm8002)
                locatedLines.Add($"sm8002 AT %QX{ADDR_SM_BASE}.0 : BOOL;");
            if (ctx.UseSm8013)
                locatedLines.Add($"sm8013 AT %QX{ADDR_SM_BASE}.1 : BOOL;");

            if (locatedLines.Count > 0)
                blocks.Add("VAR\n" + string.Join("\n", locatedLines.Select(ln => "  " + ln)) + "\nEND_VAR");

            // ---- Located INTs(D 暫存器)----
            var intLines = new List<string>();
            foreach (int i in ctx.DUsed.OrderBy(v => v))
            {
                string n = SafeVarName($"d{i}");
                string addr = $"%QW{101 + i}";
                intLines.Add($"{n} AT {addr} : INT;");
            }
            if (ctx.LinearStateUsed)
                intLines.Add("state AT %QW100 : INT;");

            if (intLines.Count > 0)
                blocks.Add("VAR\n" + string.Join("\n", intLines.Select(ln => "  " + ln)) + "\nEND_VAR");

            // ---- TIME 型 D 暫存器(作計時器 PT)----
            var timeLines = new List<string>();
            foreach (int i in ctx.DPtUsed.OrderBy(v => v))
            {
                string n = SafeVarName($"d{i}");
                timeLines.Add($"{n} : TIME := T#0ms;");
            }
            foreach (string ptVar in ctx.TimerPtVars.OrderBy(v => v, System.StringComparer.Ordinal))
            {
                timeLines.Add($"{ptVar} : TIME := T#0ms;");
            }
            if (timeLines.Count > 0)
                blocks.Add("VAR\n" + string.Join("\n", timeLines.Select(ln => "  " + ln)) + "\nEND_VAR");

            // ---- FB 實例(不 located,須獨立 VAR 區塊)----
            var fbLines = new List<string>();
            foreach (int i in ctx.TimerUsed.OrderBy(v => v))
                fbLines.Add($"{SafeVarName($"t{i}")} : TON;");
            foreach (int i in ctx.CounterUsed.OrderBy(v => v))
                fbLines.Add($"{SafeVarName($"c{i}")} : CTU;");

            var rtrigVals = new HashSet<string>(ctx.RtrigForPls.Values);
            var ftrigVals = new HashSet<string>(ctx.FtrigForPlf.Values);
            foreach (string trigName in rtrigVals.OrderBy(v => v, System.StringComparer.Ordinal))
                fbLines.Add($"{trigName} : R_TRIG;");
            foreach (string trigName in ftrigVals.OrderBy(v => v, System.StringComparer.Ordinal))
                fbLines.Add($"{trigName} : F_TRIG;");

            // LDP/LDF/ANDP/ANDF/ORP/ORF 的邊緣偵測 trig
            foreach (var kv in ctx.EdgeTrigs
                         .OrderBy(e => e.Key.Item1, System.StringComparer.Ordinal)
                         .ThenBy(e => e.Key.Item2, System.StringComparer.Ordinal))
            {
                string kind = kv.Key.Item1;
                string trigName = kv.Value;
                bool already = rtrigVals.Contains(trigName) || ftrigVals.Contains(trigName);
                if (already) continue;
                string fbType = kind == "R" ? "R_TRIG" : "F_TRIG";
                fbLines.Add($"{trigName} : {fbType};");
            }
            // SM8013 產生器配對
            if (ctx.UseSm8013)
            {
                fbLines.Add("sm8013_t0 : TON;");
                fbLines.Add("sm8013_t1 : TON;");
            }
            if (fbLines.Count > 0)
                blocks.Add("VAR\n" + string.Join("\n", fbLines.Select(ln => "  " + ln)) + "\nEND_VAR");

            // ---- SM8002 首掃描輔助 ----
            if (ctx.UseSm8002)
                blocks.Add("VAR\n  sm8002_first_scan : BOOL := TRUE;\nEND_VAR");

            // ---- 並聯-STL 影像表影子變數 ----
            if (ctx.ParallelStl && ctx.SUsed.Count > 0)
            {
                var shadowLines = new List<string>();
                foreach (int sidx in ctx.SUsed.OrderBy(v => v))
                {
                    string sname = SafeVarName($"s{sidx}");
                    shadowLines.Add($"{sname}_next : BOOL;");
                }
                blocks.Add("VAR\n" + string.Join("\n", shadowLines.Select(ln => "  " + ln)) + "\nEND_VAR");
            }

            return string.Join("\n", blocks);
        }

        // ------------------------------------------------------------------
        // 15. 特殊繼電器輔助
        // ------------------------------------------------------------------

        /// <summary>SM8002 與 SM8013 合成之序章敘述。對應 emit_special_relay_init。</summary>
        public static List<Statement> EmitSpecialRelayInit(Context ctx)
        {
            var outList = new List<Statement>();
            if (ctx.UseSm8002)
            {
                outList.Add(new Statement("ASSIGN", "sm8002 := sm8002_first_scan;"));
                outList.Add(new Statement("ASSIGN", "sm8002_first_scan := FALSE;"));
            }
            if (ctx.UseSm8013)
            {
                outList.Add(new Statement("TIMER",
                    "sm8013_t0(IN := (NOT sm8013_t1.Q), PT := T#500ms);"));
                outList.Add(new Statement("TIMER",
                    "sm8013_t1(IN := sm8013_t0.Q, PT := T#500ms);"));
                outList.Add(new Statement("ASSIGN", "sm8013 := sm8013_t0.Q;"));
            }
            return outList;
        }

        // ------------------------------------------------------------------
        // 16. 組裝 — 組出最終 .st 文字
        // ------------------------------------------------------------------

        /// <summary>最終組裝。對應 assemble。</summary>
        public static string Assemble(Context ctx, List<Statement> prelude,
                                      List<Statement> preStl, List<Statement> stl)
        {
            // 修補 pre_stl 內的 placeholder
            var fixedPre = new List<Statement>();
            foreach (var s in preStl)
            {
                var ps = PostprocessStmt(s, ctx, ctx.LinearStateMap);
                if (ps != null) fixedPre.Add(ps);
            }

            // 最終解析殘留的 __TON__N__ / __CTU__N__ placeholder(此時跨所有區塊的
            // call list 已完整)。必須在 build_var_blocks 之前,因為解析跨步多 PT 的
            // 計時器會配置 tn_pt 選擇器變數,VAR 區塊須宣告之。
            prelude = ResolveTimerPlaceholders(prelude, ctx);
            fixedPre = ResolveTimerPlaceholders(fixedPre, ctx);
            stl = ResolveTimerPlaceholders(stl, ctx);
            prelude = ResolveCounterPlaceholders(prelude, ctx);
            fixedPre = ResolveCounterPlaceholders(fixedPre, ctx);
            stl = ResolveCounterPlaceholders(stl, ctx);

            string varBlocks = BuildVarBlocks(ctx);

            var bodyLines = new List<string>();

            // ---- 邊緣 trig tick:rtrig_x0(CLK := x0); 等 ----
            if (ctx.EdgeTrigs.Count > 0)
            {
                foreach (var kv in ctx.EdgeTrigs
                             .OrderBy(e => e.Key.Item1, System.StringComparer.Ordinal)
                             .ThenBy(e => e.Key.Item2, System.StringComparer.Ordinal))
                {
                    string opdStr = kv.Key.Item2;
                    string trigName = kv.Value;
                    bodyLines.Add($"  {trigName}(CLK := {opdStr});");
                }
                bodyLines.Add("");
            }

            foreach (var s in prelude)
            {
                foreach (var ln in SplitLines(s.Text))
                    bodyLines.Add("  " + ln);
                bodyLines.Add("");
            }

            // ---- 影像表快照(僅並聯 STL)----
            if (ctx.ParallelStl && ctx.SUsed.Count > 0)
            {
                foreach (int sidx in ctx.SUsed.OrderBy(v => v))
                {
                    string sname = SafeVarName($"s{sidx}");
                    bodyLines.Add($"  {sname}_next := {sname};");
                }
                bodyLines.Add("");
            }

            foreach (var s in fixedPre)
            {
                foreach (var ln in SplitLines(s.Text))
                    bodyLines.Add("  " + ln);
                bodyLines.Add("");
            }
            foreach (var s in stl)
            {
                foreach (var ln in SplitLines(s.Text))
                    bodyLines.Add("  " + ln);
                bodyLines.Add("");
            }

            // ---- 影像表提交(僅並聯 STL)----
            if (ctx.ParallelStl && ctx.SUsed.Count > 0)
            {
                foreach (int sidx in ctx.SUsed.OrderBy(v => v))
                {
                    string sname = SafeVarName($"s{sidx}");
                    bodyLines.Add($"  {sname} := {sname}_next;");
                }
                bodyLines.Add("");
            }

            // 收掉尾端空行
            while (bodyLines.Count > 0 && bodyLines[bodyLines.Count - 1].Trim().Length == 0)
                bodyLines.RemoveAt(bodyLines.Count - 1);

            string body = string.Join("\n", bodyLines);

            // var_blocks 每行縮排兩格
            string indentedVars = string.Join("\n", SplitLines(varBlocks).Select(ln => "  " + ln));

            return
                $"PROGRAM {ctx.ProgramName}\n" +
                $"{indentedVars}\n" +
                "\n" +
                $"{body}\n" +
                "END_PROGRAM\n" +
                "\n" +
                "CONFIGURATION Config0\n" +
                "  RESOURCE Res0 ON PLC\n" +
                $"    TASK Main_Task(INTERVAL := T#{ctx.TaskMs}ms, PRIORITY := 0);\n" +
                $"    PROGRAM Inst0 WITH Main_Task : {ctx.ProgramName};\n" +
                "  END_RESOURCE\n" +
                "END_CONFIGURATION\n";
        }

        // ------------------------------------------------------------------
        // 17. Lint
        // ------------------------------------------------------------------

        // monitoring.py located 行規則:含 " AT "、含 "%"、不含 "(*"/"*)";
        // 形狀 NAME AT %ADDR : TYPE;(可選 := default),token 間恰一個 ASCII 空格。
        private static readonly Regex LocatedRe = new Regex(
            @"^[A-Za-z_]\w* AT %[IQM][XWDLB]\d+(\.\d)? : [A-Z]+(\s*:=\s*\S+)?;\s*$");

        private static readonly Regex AddrRe = new Regex(@"^([A-Za-z_]\w*)\s+AT\s+(%\w+[\d.]*)\s*:");
        private static readonly Regex ConfigRe = new Regex(@"^CONFIGURATION\b");
        private static readonly Regex VarRe = new Regex(@"^VAR(\s|$)");
        private static readonly Regex IdentStartRe = new Regex(@"^([A-Za-z_]\w*)");
        private static readonly Regex ProgOrConfigRe = new Regex(@"^(PROGRAM|CONFIGURATION)\b");
        private static readonly Regex DeclTypeRe = new Regex(
            @"^[A-Za-z_]\w*\s*:\s*(BOOL|INT|TIME|TON|CTU|R_TRIG|F_TRIG|DINT|REAL|WORD)\b");
        private static readonly Regex AssignLhsRe = new Regex(@"^([A-Za-z_]\w*)\s*:=");
        private static readonly Regex FbCallRe = new Regex(@"^([A-Za-z_]\w*)\(");
        private static readonly Regex FbDeclRe = new Regex(@"^([A-Za-z_]\w*)\s*:\s*(TON|CTU|R_TRIG|F_TRIG)\b");
        private static readonly Regex FbCallAnyRe = new Regex(@"\b([A-Za-z_]\w*)\(");

        private static readonly HashSet<string> StKeywords = new HashSet<string>
        {
            "if", "then", "elsif", "else", "end_if", "case", "of", "end_case",
            "for", "to", "by", "do", "end_for", "while", "end_while", "repeat",
            "until", "end_repeat", "return", "exit", "and", "or", "xor", "not",
            "mod", "true", "false",
        };

        /// <summary>驗證產生的 ST 是否符合憲章。回傳警告清單。對應 lint。</summary>
        public static List<string> Lint(string stText)
        {
            var warnings = new List<string>();
            var lines = SplitLines(stText);

            for (int idx = 0; idx < lines.Count; idx++)
            {
                int n = idx + 1;
                string raw = lines[idx];
                string line = raw.TrimEnd();
                string stripped = line.Trim();
                if (stripped.Contains(" AT ") && stripped.Contains("%")
                    && !stripped.Contains("(*") && !stripped.Contains("*)"))
                {
                    if (!LocatedRe.IsMatch(stripped))
                        warnings.Add(
                            $"Line {n}: located variable does not match the " +
                            $"single-space monitoring.py rule: {ReprStr(stripped)}");
                }
                if (raw.Contains('\t'))
                    warnings.Add($"Line {n}: contains a TAB character");
            }

            // ---- 位址重疊檢查 ----
            var seenAddr = new Dictionary<string, string>();
            for (int idx = 0; idx < lines.Count; idx++)
            {
                int n = idx + 1;
                string s = lines[idx].Trim();
                var m = AddrRe.Match(s);
                if (m.Success)
                {
                    string var = m.Groups[1].Value;
                    string addr = m.Groups[2].Value;
                    if (seenAddr.TryGetValue(addr, out string prev) && prev != var)
                        warnings.Add(
                            $"Line {n}: address {addr} already used by " +
                            $"{ReprStr(prev)}; {ReprStr(var)} collides with it");
                    else
                        seenAddr[addr] = var;
                }
            }

            // ---- 未宣告變數檢查 ----
            var declared = new HashSet<string>();
            bool inVar = false;
            bool inConfig = false;
            foreach (var raw in lines)
            {
                string s = raw.Trim();
                if (ConfigRe.IsMatch(s)) inConfig = true;
                if (inConfig) continue;
                if (VarRe.IsMatch(s)) { inVar = true; continue; }
                if (s == "END_VAR") { inVar = false; continue; }
                if (inVar)
                {
                    var m = IdentStartRe.Match(s);
                    if (m.Success) declared.Add(m.Groups[1].Value.ToLowerInvariant());
                }
            }

            inConfig = false;
            for (int idx = 0; idx < lines.Count; idx++)
            {
                int n = idx + 1;
                string s = lines[idx].Trim();
                if (ProgOrConfigRe.IsMatch(s))
                {
                    if (s.StartsWith("CONFIGURATION")) inConfig = true;
                }
                if (inConfig || s.Length == 0 || s.StartsWith("(*")) continue;
                // 跳過 VAR 區塊內的宣告行(也含 ':=')
                if (s.Contains(" AT ") || DeclTypeRe.IsMatch(s)) continue;
                // 指派 LHS:name :=
                var mAssign = AssignLhsRe.Match(s);
                if (mAssign.Success)
                {
                    string name = mAssign.Groups[1].Value.ToLowerInvariant();
                    if (!declared.Contains(name) && !StKeywords.Contains(name))
                        warnings.Add($"Line {n}: assignment to undeclared variable {ReprStr(name)}");
                }
                // FB 呼叫:name(
                var mCall = FbCallRe.Match(s);
                if (mCall.Success)
                {
                    string name = mCall.Groups[1].Value.ToLowerInvariant();
                    if (!declared.Contains(name) && !StKeywords.Contains(name))
                        warnings.Add($"Line {n}: call to undeclared function block {ReprStr(name)}");
                }
            }

            // ---- 孤兒 FB 檢查 ----
            var fbDecls = new Dictionary<string, int>();
            var fbCalled = new HashSet<string>();
            bool inConfig2 = false;
            for (int idx = 0; idx < lines.Count; idx++)
            {
                int n = idx + 1;
                string s = lines[idx].Trim();
                if (ConfigRe.IsMatch(s)) inConfig2 = true;
                if (inConfig2) continue;
                var m = FbDeclRe.Match(s);
                if (m.Success) { fbDecls[m.Groups[1].Value.ToLowerInvariant()] = n; continue; }
                foreach (Match cm in FbCallAnyRe.Matches(s))
                    fbCalled.Add(cm.Groups[1].Value.ToLowerInvariant());
            }
            foreach (var kv in fbDecls.OrderBy(kv => kv.Value))
            {
                if (!fbCalled.Contains(kv.Key))
                    warnings.Add(
                        $"Line {kv.Value}: function block {ReprStr(kv.Key)} declared but never called " +
                        $"-- output stuck at 0/FALSE (a dropped timer/counter call?).");
            }

            return warnings;
        }

        // ------------------------------------------------------------------
        // 18. 啟動互鎖邏輯提示
        // ------------------------------------------------------------------

        /// <summary>偵測「啟動互鎖 M 從未在正常結束路徑清除」。對應 _check_startup_interlock。</summary>
        public static List<string> CheckStartupInterlock(List<Instr> preStl, List<STLBlock> blocks)
        {
            var warnings = new List<string>();

            // 1. 啟動互鎖 M = 在第一個 SET S 之前出現的 ANI Mn。
            var interlockM = new HashSet<int>();
            bool seenFirstSetS = false;
            foreach (var instr in preStl)
            {
                if (instr.Op == "SET" && instr.Args.Count > 0)
                {
                    try
                    {
                        var r = ParseOperand(instr.Args[0]);
                        if (r.prefix == "S") seenFirstSetS = true;
                    }
                    catch { }
                }
                if (!seenFirstSetS && instr.Op == "ANI" && instr.Args.Count > 0)
                {
                    try
                    {
                        var r = ParseOperand(instr.Args[0]);
                        if (r.prefix == "M") interlockM.Add(r.index);
                    }
                    catch { }
                }
            }
            if (interlockM.Count == 0)
                return warnings;

            // 2. 這些 M 之中,哪些在任一 STL 區塊內被 RST?
            var rstInStl = new HashSet<int>();
            foreach (var b in blocks)
            {
                foreach (var instr in b.Instrs)
                {
                    if (instr.Op == "RST" && instr.Args.Count > 0)
                    {
                        try
                        {
                            var r = ParseOperand(instr.Args[0]);
                            if (r.prefix == "M") rstInStl.Add(r.index);
                        }
                        catch { }
                    }
                }
            }

            // 3. 從未在任何狀態 RST 的互鎖 M → 正常結束不會釋放它。
            foreach (int m in interlockM.OrderBy(v => v))
            {
                if (!rstInStl.Contains(m))
                    warnings.Add(
                        $"M{m} 用作啟動互鎖(啟動前有 ANI M{m}),但沒有任何 STL 狀態用 " +
                        $"RST M{m} 清除它 -- 流程正常結束(例如停止鈕進入結束狀態)後 M{m} " +
                        $"仍鎖定,將無法用啟動鈕重啟,只能靠緊急停止清除。若要結束後能重啟," +
                        $"在結束狀態的 IL 加一行 RST M{m}。");
            }
            return warnings;
        }
    }
}
