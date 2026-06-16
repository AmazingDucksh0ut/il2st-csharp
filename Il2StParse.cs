// ============================================================================
// Il2StParse.cs
// 路徑:Assets/Scripts/Transpiler/Il2StParse.cs
// 說明:CSV 解析與運算元命名/位址分配。對應 il2st.py 的:
//         3. Parsing -- CSV -> list[Instr]（含 GX Works3 匯出自動正規化）
//         4. Operand naming / address allocation
//         7. Operand -> Expression
//
// 【移植原則】逐位元組等價。X/Y 八進位、運算元前綴語意、Expr 對應與 Python 1:1。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PLC.Transpiler
{
    public static partial class Il2St
    {
        // ---- 正規表示式(對應 Python re 模式;以 ^…$ 錨定首尾,等價 re.match 全式)----
        private static readonly Regex StepRe = new Regex(@"^\d+$");
        private static readonly Regex OperandRe = new Regex(@"^(SM\d+|[A-Z])(\d+)$", RegexOptions.IgnoreCase);
        private static readonly Regex KConstRe = new Regex(@"^K(-?\d+)$", RegexOptions.IgnoreCase);
        private static readonly Regex DRegRe = new Regex(@"^D(\d+)$", RegexOptions.IgnoreCase);
        private static readonly Regex SmRe = new Regex(@"^SM(\d+)$");
        private static readonly Regex MSpecialRe = new Regex(@"^M(8000|8002|8013)$");

        // ------------------------------------------------------------------
        // 最小 CSV/TSV 讀取器(對應 Python csv.reader 對本專案輸入之行為)
        // ------------------------------------------------------------------

        /// <summary>把 CSV/TSV 文字解析為列(處理引號、雙引號跳脫、\r\n/\n)。</summary>
        private static List<List<string>> ReadCsvRows(string text, char delimiter)
        {
            var rows = new List<List<string>>();
            if (string.IsNullOrEmpty(text)) return rows;

            int i = 0, n = text.Length;
            var field = new StringBuilder();
            var row = new List<string>();

            while (i < n)
            {
                field.Clear();
                if (text[i] == '"')
                {
                    // 引號欄
                    i++;
                    while (i < n)
                    {
                        char c = text[i];
                        if (c == '"')
                        {
                            if (i + 1 < n && text[i + 1] == '"') { field.Append('"'); i += 2; continue; }
                            i++;
                            break;
                        }
                        field.Append(c);
                        i++;
                    }
                    // 收尾引號後、分隔/換行前的殘餘字元一併附上(對齊 csv 寬鬆行為)
                    while (i < n && text[i] != delimiter && text[i] != '\n' && text[i] != '\r')
                    {
                        field.Append(text[i]);
                        i++;
                    }
                }
                else
                {
                    while (i < n && text[i] != delimiter && text[i] != '\n' && text[i] != '\r')
                    {
                        field.Append(text[i]);
                        i++;
                    }
                }

                row.Add(field.ToString());

                if (i < n && text[i] == delimiter)
                {
                    i++;
                    continue; // 下一欄
                }

                // 列尾(換行或 EOF)
                if (i < n && (text[i] == '\n' || text[i] == '\r'))
                {
                    if (text[i] == '\r' && i + 1 < n && text[i + 1] == '\n') i++;
                    i++;
                }
                rows.Add(row);
                row = new List<string>();
            }

            return rows;
        }

        // ------------------------------------------------------------------
        // GX Works3 匯出偵測與正規化
        // ------------------------------------------------------------------

        /// <summary>啟發式:GX Works3 IL 匯出帶有「Step No.」+「I/O」表頭。對應 _is_gxworks3_export。</summary>
        public static bool IsGxworks3Export(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string head = text.Length <= 2000 ? text : text.Substring(0, 2000);
            return head.Contains("Step No.") && head.Contains("I/O");
        }

        /// <summary>把 GX Works3 七欄匯出正規化成 il2st 預期的 3 欄 CSV。對應 _normalize_gxworks3。</summary>
        public static string NormalizeGxworks3(string text)
        {
            string head = text.Length <= 2000 ? text : text.Substring(0, 2000);
            char delim = head.Contains('\t') ? '\t' : ',';

            var raw = ReadCsvRows(text, delim);
            // 每格 strip
            var rows = raw.Select(r => r.Select(c => c.Trim()).ToList()).ToList();

            int headerIdx = -1;
            for (int idx = 0; idx < rows.Count; idx++)
            {
                if (rows[idx].Count > 0 && rows[idx][0] == "Step No.")
                {
                    headerIdx = idx;
                    break;
                }
            }
            if (headerIdx < 0) return text; // 並非 GX 匯出,退回

            var dataRows = rows.Skip(headerIdx + 1).ToList();

            // (step, instr, operands)
            var outRows = new List<(int step, string instr, List<string> opds)>();
            foreach (var r0 in dataRows)
            {
                var r = new List<string>(r0);
                if (!r.Any(c => !string.IsNullOrEmpty(c))) continue;
                while (r.Count < 4) r.Add("");
                string stepCell = r[0];
                // GX 欄序:Step No. | Line Statement | Instruction | I/O (Device) | Blank | P/I | Note
                string instrCell = r[2];
                string operandCell = r[3];
                if (!string.IsNullOrEmpty(stepCell) && StepRe.IsMatch(stepCell))
                {
                    var opds = new List<string>();
                    if (!string.IsNullOrEmpty(operandCell)) opds.Add(operandCell);
                    outRows.Add((int.Parse(stepCell, CultureInfo.InvariantCulture), instrCell, opds));
                }
                else
                {
                    // 接續列:operand-only,附到上一條指令
                    if (outRows.Count > 0 && !string.IsNullOrEmpty(operandCell))
                        outRows[outRows.Count - 1].opds.Add(operandCell);
                }
            }

            // 輸出 3 欄 CSV:step,instr,"op1 op2 op3"
            var sb = new StringBuilder();
            sb.Append("step,instr,operand\n");
            foreach (var (step, instr, opds) in outRows)
            {
                string operand = opds.Count > 0 ? string.Join(" ", opds) : "";
                sb.Append(CsvField(IntStr(step)));
                sb.Append(',');
                sb.Append(CsvField(instr));
                sb.Append(',');
                sb.Append(CsvField(operand));
                sb.Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>RFC 4180 最小引號(對齊 csv.writer QUOTE_MINIMAL)。</summary>
        private static string CsvField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        // ------------------------------------------------------------------
        // 3. parse_csv / validate_instructions
        // ------------------------------------------------------------------

        /// <summary>把 CSV 文字解析為 Instr 清單。對應 parse_csv。</summary>
        public static List<Instr> ParseCsv(string text)
        {
            if (text == null) text = "";
            // 去掉可能的 UTF-8/UTF-16 BOM 字元(Unity 端輸入通常已無 BOM)
            if (text.Length > 0 && text[0] == '﻿') text = text.Substring(1);

            if (IsGxworks3Export(text))
                text = NormalizeGxworks3(text);

            var rows = ReadCsvRows(text, ',');
            if (rows.Count == 0)
                throw new CsvParseError("CSV is empty");

            // 偵測表頭列:第一格不是純整數則丟棄。
            string firstCell = (rows[0].Count > 0) ? rows[0][0].Trim() : "";
            if (!StepRe.IsMatch(firstCell))
                rows = rows.Skip(1).ToList();

            var instrs = new List<Instr>();
            for (int i = 0; i < rows.Count; i++)
            {
                int lineNo = i + 1;
                var cells = rows[i].Select(c => c.Trim()).ToList();
                if (!cells.Any(c => !string.IsNullOrEmpty(c))) continue;

                if (cells.Count < 2)
                    throw new CsvParseError(
                        $"Row {lineNo}: need at least 2 columns (step, instr); got {ReprRow(rows[i])}");

                if (!StepRe.IsMatch(cells[0]))
                    throw new CsvParseError(
                        $"Row {lineNo}: column 1 must be an integer step; got {ReprStr(cells[0])}");

                int step = int.Parse(cells[0], CultureInfo.InvariantCulture);
                string op = cells[1].ToUpperInvariant();

                var args = new List<string>();
                for (int c = 2; c < cells.Count; c++)
                {
                    string cell = cells[c];
                    if (!string.IsNullOrEmpty(cell))
                        args.AddRange(cell.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
                }

                instrs.Add(new Instr(step, op, args, lineNo));
            }

            return instrs;
        }

        /// <summary>任何未知指令直接硬失敗。對應 validate_instructions。</summary>
        public static void ValidateInstructions(List<Instr> instrs)
        {
            foreach (var instr in instrs)
            {
                if (!AllowedInstrs.Contains(instr.Op))
                {
                    string supported = string.Join(", ", AllowedInstrs.OrderBy(x => x, StringComparer.Ordinal));
                    throw new UnknownInstructionError(
                        $"Row {instr.LineNo} (step {instr.Step}): " +
                        $"instruction {ReprStr(instr.Op)} is outside the supported set " +
                        $"(Lab 1-15). Supported: [{supported}]");
                }
            }
        }

        // 簡易 Python repr 近似(僅用於錯誤訊息;錯誤路徑會中止,不影響 .st 輸出)
        private static string ReprStr(string s) => "'" + s + "'";
        private static string ReprRow(List<string> row) =>
            "[" + string.Join(", ", row.Select(ReprStr)) + "]";

        // ------------------------------------------------------------------
        // 4. 運算元命名 / 位址分配
        // ------------------------------------------------------------------

        /// <summary>把 X/Y 運算元的數字部分依三菱八進位慣例解析,回傳十進位 bit 索引。對應 _parse_xy_octal。</summary>
        public static int ParseXyOctal(string prefix, string digits, string origToken)
        {
            if (string.IsNullOrEmpty(digits) || digits.Any(c => "01234567".IndexOf(c) < 0))
                throw new Il2StError(
                    $"{ReprStr(origToken)}: {prefix}{digits} is not a valid Mitsubishi " +
                    $"address. {prefix} numbering is octal: digits 8 and 9 are not " +
                    $"used (legal: {prefix}0..{prefix}7, {prefix}10..{prefix}17, ...).");

            int bitIdx = System.Convert.ToInt32(digits, 8);
            if (bitIdx > 15)
                throw new Il2StError(
                    $"{ReprStr(origToken)}: {prefix}{digits} (octal) = bit {bitIdx}, " +
                    $"which exceeds the supported range. il2st maps {prefix}0..{prefix}17 " +
                    $"(octal, i.e. 16 points) to a dedicated 2-byte zone in %QX; " +
                    $"{prefix}20 and above are not supported.");
            return bitIdx;
        }

        /// <summary>_parse_xy_octal 的反向:十進位 bit 索引 → 三菱八進位標籤(小寫 ST 變數名)。對應 _xy_canonical_name。</summary>
        public static string XyCanonicalName(string prefix, int bitIdx)
        {
            return prefix.ToLowerInvariant() + System.Convert.ToString(bitIdx, 8);
        }

        /// <summary>把運算元解析為 (prefix, index, original)。對應 parse_operand。</summary>
        public static (string prefix, int index, string original) ParseOperand(string opd)
        {
            string opdU = opd.ToUpperInvariant().Trim();
            if (string.IsNullOrEmpty(opdU))
                throw new Il2StError("Empty operand");

            // 常數
            var mK = KConstRe.Match(opdU);
            if (mK.Success)
                return ("K", int.Parse(mK.Groups[1].Value, CultureInfo.InvariantCulture), opdU);

            // SM 前綴特殊繼電器
            if (opdU.StartsWith("SM", StringComparison.Ordinal))
            {
                var mSm = SmRe.Match(opdU);
                if (!mSm.Success)
                    throw new Il2StError($"Bad SM operand: {ReprStr(opd)}");
                return ("SM", int.Parse(mSm.Groups[1].Value, CultureInfo.InvariantCulture), opdU);
            }

            // FX3 風格 M 特殊繼電器:M8000 / M8002 / M8013
            var mMs = MSpecialRe.Match(opdU);
            if (mMs.Success)
                return ("SM", int.Parse(mMs.Groups[1].Value, CultureInfo.InvariantCulture), "SM" + mMs.Groups[1].Value);

            // 一般 前綴 + 數字
            var m = OperandRe.Match(opdU);
            if (m.Success)
            {
                string prefix = m.Groups[1].Value;
                string digits = m.Groups[2].Value;
                if (prefix == "X" || prefix == "Y")
                {
                    int bitIdx = ParseXyOctal(prefix, digits, opdU);
                    return (prefix, bitIdx, opdU);
                }
                if (prefix == "M" || prefix == "S" || prefix == "T" || prefix == "C" || prefix == "D")
                    return (prefix, int.Parse(digits, CultureInfo.InvariantCulture), opdU);
            }

            throw new Il2StError($"Unrecognised operand: {ReprStr(opd)}");
        }

        // ------------------------------------------------------------------
        // 7. 運算元 -> Expr(以副作用記錄使用於 ctx)
        // ------------------------------------------------------------------

        public static Expr OperandToExpr(string opd, Context ctx)
        {
            var (prefix, idx, _) = ParseOperand(opd);

            if (prefix == "SM")
            {
                if (idx == 8000) { ctx.UseSm8000 = true; return new Const(true); }
                if (idx == 8002) { ctx.UseSm8002 = true; return new Var("sm8002"); }
                if (idx == 8013) { ctx.UseSm8013 = true; return new Var("sm8013"); }
                throw new Il2StError($"Unsupported special relay: SM{idx}");
            }

            if (prefix == "X") { ctx.XUsed.Add(idx); return new Var(SafeVarName(XyCanonicalName("X", idx))); }
            if (prefix == "Y") { ctx.YUsed.Add(idx); return new Var(SafeVarName(XyCanonicalName("Y", idx))); }
            if (prefix == "M") { ctx.MUsed.Add(idx); return new Var(SafeVarName($"m{idx}")); }
            if (prefix == "S") { ctx.SUsed.Add(idx); return new Var(SafeVarName($"s{idx}")); }
            if (prefix == "T") { ctx.TimerUsed.Add(idx); return new TimerQ(SafeVarName($"t{idx}")); }
            if (prefix == "C") { ctx.CounterUsed.Add(idx); return new CounterQ(SafeVarName($"c{idx}")); }
            if (prefix == "D") { ctx.DUsed.Add(idx); return new Var(SafeVarName($"d{idx}")); }

            throw new Il2StError($"Cannot map operand {ReprStr(opd)} to expression");
        }
    }
}
