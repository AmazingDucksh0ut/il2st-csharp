// ============================================================================
// Il2StCore.cs
// 路徑:Assets/Scripts/Transpiler/Il2StCore.cs
// 說明:C# 版轉譯器主類別與常數/輔助函式,以及對外入口 Convert()。
//       對應 il2st.py 的:
//         1. Constants / configuration
//         （含 _split_cmp_op、safe_var_name、k_to_time_literal 等模組級工具）
//         18. convert()
//
// 【移植原則】逐位元組等價。常數、保留字、改名表與 Python 1:1。
//
// 【刻意不移植的死碼】
//   Python 檔頭的 ADDR_BASE dict、CV_ADDR_PREFIX、_bit_addr 在原始碼中
//   「定義但從未被引用」,且其內容(X→%QX100、Y→%QX0、S→%QX120)與實際輸出
//   (build_var_blocks 算出的 X→%QX0、Y→%QX2、S→%QX200)互相矛盾。
//   本移植以「實際輸出」為準(見 Il2StAssemble.BuildVarBlocks),不複製死碼,
//   因此 C# 輸出與 Python 實際輸出逐位元組一致。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PLC.Transpiler
{
    /// <summary>
    /// FX5U 指令表(IL)→ OpenPLC v3 結構化文字(ST)轉譯器 — C# 等價版。
    /// 主 API:Il2St.Convert(csvText, programName, taskMs)。
    /// </summary>
    public static partial class Il2St
    {
        // ------------------------------------------------------------------
        // 1. 常數 / 設定
        // ------------------------------------------------------------------

        public const int K_PER_TICK_MS = 100;  // FX5U 預設計時器時基 = 100 ms

        // 位址分區(OpenPLC %QX byte 偏移)。X/Y 由 HMI-loopback 慣例固定
        // (X→bytes 0..1、Y→bytes 2..3);M/S/SM 各自分到不重疊的連續區塊。
        public const int ADDR_M_BASE = 110;
        public const int ADDR_S_BASE = 200;
        public const int ADDR_SM_BASE = 400;
        public const int ADDR_M_MAX_BYTE = ADDR_S_BASE - 1;   // M 須低於 S
        public const int ADDR_S_MAX_BYTE = ADDR_SM_BASE - 1;  // S 須低於 SM

        // 支援的指令集(Lab 01–15)
        public static readonly HashSet<string> AllowedInstrs = new HashSet<string>
        {
            // Boolean
            "LD", "LDI", "AND", "ANI", "OR", "ORI", "OUT", "END",
            // Block / stack
            "ANB", "ORB",
            "MPS", "MRD", "MPP",
            // Edge variants (P=rising, F=falling)
            "PLS", "PLF",
            "LDP", "LDF", "ANDP", "ANDF", "ORP", "ORF",
            // Latch
            "SET", "RST",
            // Step
            "STL", "RET",
            // Data
            "MOV", "INC", "INCP", "DEC", "DECP", "ZRST", "CMP",
            // Comparison contacts (LD<= D0 K0 style)
            "LD=", "LD<>", "LD<", "LD>", "LD<=", "LD>=",
            "AND=", "AND<>", "AND<", "AND>", "AND<=", "AND>=",
            "OR=", "OR<>", "OR<", "OR>", "OR<=", "OR>=",
        };

        // 比較運算子集合。長者優先以避免 "<" 誤匹配 "<=" / "<>" 開頭。
        private static readonly string[] CmpOpsByLenDesc =
            { "<=", ">=", "<>", "=", "<", ">" };

        // 保留字(大小寫不敏感)。撞名的變數自動改名。
        public static readonly HashSet<string> ReservedWords = new HashSet<string>
        {
            // IEC 61131-3 ST core
            "program", "end_program", "function", "end_function",
            "function_block", "end_function_block",
            "configuration", "end_configuration", "resource", "end_resource",
            "var", "var_input", "var_output", "var_in_out", "var_global",
            "var_external", "var_temp", "end_var",
            "constant", "retain", "non_retain",
            "at", "with", "task", "interval", "priority",
            "if", "then", "elsif", "else", "end_if",
            "case", "of", "end_case",
            "for", "to", "by", "do", "end_for",
            "while", "end_while",
            "repeat", "until", "end_repeat",
            "exit", "return",
            "true", "false",
            "and", "or", "xor", "not", "mod",
            // SFC
            "step", "end_step", "initial_step",
            "transition", "end_transition", "action", "end_action",
            "from", "r_edge", "f_edge", "nil",
            // Types
            "type", "end_type", "struct", "end_struct",
            "bool", "byte", "word", "dword", "lword",
            "sint", "int", "dint", "lint",
            "usint", "uint", "udint", "ulint",
            "real", "lreal", "time", "date", "tod", "dt",
            "string", "wstring",
            "time_of_day", "date_and_time",
            // Standard FBs
            "ton", "tof", "tp",
            "ctu", "ctd", "ctud",
            "r_trig", "f_trig",
            "sr", "rs",
            // Standard funcs we use
            "int_to_time",
        };

        // 撞保留字時的自動改名表。
        public static readonly Dictionary<string, string> RenameMap = new Dictionary<string, string>
        {
            { "step", "state" },
            { "t", "t_var" },
            { "d", "d_var" },
            { "s", "s_var" },
            { "int", "int_var" },
            { "time", "time_var" },
        };

        // ------------------------------------------------------------------
        // 模組級工具
        // ------------------------------------------------------------------

        /// <summary>
        /// 若 op 是比較接點指令(如 'LD&lt;=' / 'AND&lt;'),回傳 (base, cmpOp);
        /// 否則回傳 null。對應 Python _split_cmp_op。
        /// </summary>
        public static (string Base, string Op)? SplitCmpOp(string op)
        {
            // CmpOpsByLenDesc 已依長度由大到小排列,等價於 sorted(key=len, reverse=True)
            foreach (string cmp in CmpOpsByLenDesc)
            {
                if (op.EndsWith(cmp, StringComparison.Ordinal))
                {
                    string baseStr = op.Substring(0, op.Length - cmp.Length);
                    if (baseStr == "LD" || baseStr == "AND" || baseStr == "OR")
                        return (baseStr, cmp);
                }
            }
            return null;
        }

        /// <summary>
        /// 回傳 name 的小寫版本;若撞保留字則改名。對應 Python safe_var_name。
        /// </summary>
        public static string SafeVarName(string name)
        {
            string low = name.ToLowerInvariant();
            if (ReservedWords.Contains(low))
            {
                if (RenameMap.TryGetValue(low, out string renamed))
                    return renamed;
                return low + "_var";
            }
            return low;
        }

        /// <summary>FX5U K 計數(100 ms 單位)→ IEC TIME 字面。對應 k_to_time_literal。</summary>
        public static string KToTimeLiteral(int k)
        {
            int ms = k * K_PER_TICK_MS;
            if (ms == 0) return "T#0ms";
            return $"T#{ms}ms";
        }

        // ------------------------------------------------------------------
        // 字串/集合輔助(確保與 Python 行為一致)
        // ------------------------------------------------------------------

        /// <summary>
        /// 等價於 Python str.splitlines():以 \n / \r / \r\n 斷行,
        /// 且「結尾換行不產生尾端空字串」。逐位元組輸出需仰賴此一致性
        /// (lint 的行號才會與 Python 相同)。
        /// </summary>
        public static List<string> SplitLines(string s)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(s)) return res;
            int i = 0, n = s.Length, start = 0;
            while (i < n)
            {
                char c = s[i];
                if (c == '\n' || c == '\r')
                {
                    res.Add(s.Substring(start, i - start));
                    if (c == '\r' && i + 1 < n && s[i + 1] == '\n') i++;
                    i++;
                    start = i;
                }
                else
                {
                    i++;
                }
            }
            if (start < n) res.Add(s.Substring(start));
            return res;
        }

        /// <summary>defaultdict(list) 風格的附加。</summary>
        internal static void DictListAdd<TK, TV>(Dictionary<TK, List<TV>> d, TK k, TV v)
        {
            if (!d.TryGetValue(k, out var l))
            {
                l = new List<TV>();
                d[k] = l;
            }
            l.Add(v);
        }

        /// <summary>dict.get(k, []) 風格的取值。</summary>
        internal static List<TV> DictListGet<TK, TV>(Dictionary<TK, List<TV>> d, TK k)
        {
            return d.TryGetValue(k, out var l) ? l : new List<TV>();
        }

        // ------------------------------------------------------------------
        // 18. 對外入口 convert()
        // ------------------------------------------------------------------

        /// <summary>
        /// 主入口:CSV 文字 → .st 文字。對應 Python convert()。
        /// </summary>
        public static string Convert(string csvText, string programName = "Prac", int taskMs = 20)
        {
            List<Instr> instrs = ParseCsv(csvText);
            ValidateInstructions(instrs);

            var ctx = new Context { ProgramName = programName, TaskMs = taskMs };

            var (preStl, stlBlocks) = PreScanStl(instrs, ctx);

            List<Statement> preStlStmts = TranslatePreStl(preStl, ctx);
            List<Statement> stlStmts = TranslateStl(stlBlocks, ctx);

            // 把特殊繼電器合成當作最前面的敘述注入。
            List<Statement> prelude = EmitSpecialRelayInit(ctx);

            string stText = Assemble(ctx, prelude, preStlStmts, stlStmts);

            // lint;邏輯層提示:啟動互鎖未在正常結束路徑清除。
            List<string> issues = Lint(stText);
            issues.AddRange(CheckStartupInterlock(preStl, stlBlocks));
            if (issues.Count > 0)
            {
                string warnBlock = "\n(* il2st LINT WARNINGS:\n" +
                                   string.Join("\n", issues.Select(w => $"   - {w}")) +
                                   "\n*)\n";
                stText = stText + warnBlock;
            }

            return stText;
        }

        // 供需要 invariant 數字格式處使用(K 常數等皆為整數,ToString 已足夠)。
        internal static string IntStr(int v) => v.ToString(CultureInfo.InvariantCulture);
    }
}
