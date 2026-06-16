// ============================================================================
// Il2StStackSim.cs
// 路徑:Assets/Scripts/Transpiler/Il2StStackSim.cs
// 說明:三菱 IL 堆疊機模擬器,邊走邊建 Expr 樹。對應 il2st.py 第 8 節 StackSim。
//
// 【移植原則】逐位元組等價。LD 起新塊(push acc)、AND/OR 合併、ANB/ORB pop-合併、
//   MPS/MRD/MPP 分支堆疊、邊緣接點配 R_TRIG/F_TRIG、比較接點建 Cmp,與 Python 1:1。
// ============================================================================

using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PLC.Transpiler
{
    /// <summary>三菱堆疊機模擬器,建構 Expr 樹。</summary>
    public class StackSim
    {
        private static readonly Regex NonWordRe = new Regex("[^a-zA-Z0-9_]");

        public Context Ctx;
        public Expr Acc;            // 累加器(可為 null)
        public List<Expr> Stack;    // 區塊/分支堆疊

        public StackSim(Context ctx)
        {
            Ctx = ctx;
            Acc = null;
            Stack = new List<Expr>();
        }

        public void Reset()
        {
            Acc = null;
            Stack = new List<Expr>();
        }

        /// <summary>當 acc 仍有效時,LD/LDI 會開新塊,把舊 acc push 進堆疊。</summary>
        private void StartNewBlock()
        {
            if (Acc != null)
                Stack.Add(Acc);
        }

        // ---- 基本 IL 運算 ----

        public void Ld(string opd)
        {
            StartNewBlock();
            Acc = Il2St.OperandToExpr(opd, Ctx);
        }

        public void Ldi(string opd)
        {
            StartNewBlock();
            Acc = new Not(Il2St.OperandToExpr(opd, Ctx));
        }

        public void And_(string opd)
        {
            if (Acc == null) throw new StackError("AND with empty accumulator");
            Acc = new And(Acc, Il2St.OperandToExpr(opd, Ctx));
        }

        public void Ani(string opd)
        {
            if (Acc == null) throw new StackError("ANI with empty accumulator");
            Acc = new And(Acc, new Not(Il2St.OperandToExpr(opd, Ctx)));
        }

        public void Or_(string opd)
        {
            if (Acc == null) throw new StackError("OR with empty accumulator");
            Acc = new Or(Acc, Il2St.OperandToExpr(opd, Ctx));
        }

        public void Ori(string opd)
        {
            if (Acc == null) throw new StackError("ORI with empty accumulator");
            Acc = new Or(Acc, new Not(Il2St.OperandToExpr(opd, Ctx)));
        }

        public void Anb()
        {
            if (Stack.Count == 0) throw new StackError("ANB with empty block stack");
            Expr prev = Stack[Stack.Count - 1];
            Stack.RemoveAt(Stack.Count - 1);
            Acc = new And(prev, Acc);
        }

        public void Orb()
        {
            if (Stack.Count == 0) throw new StackError("ORB with empty block stack");
            Expr prev = Stack[Stack.Count - 1];
            Stack.RemoveAt(Stack.Count - 1);
            Acc = new Or(prev, Acc);
        }

        public void Mps()
        {
            if (Acc == null) throw new StackError("MPS with empty accumulator");
            Stack.Add(Acc);
        }

        public void Mrd()
        {
            if (Stack.Count == 0) throw new StackError("MRD with empty stack");
            Acc = Stack[Stack.Count - 1];
        }

        public void Mpp()
        {
            if (Stack.Count == 0) throw new StackError("MPP with empty stack");
            Acc = Stack[Stack.Count - 1];
            Stack.RemoveAt(Stack.Count - 1);
        }

        // ---- 邊緣偵測運算(LDP/LDF/ANDP/ANDF/ORP/ORF)----

        /// <summary>對 opd 物化一個 R_TRIG(kind='R')或 F_TRIG(kind='F'),回傳等價於其 .Q 的 Expr。</summary>
        private Expr EdgeExpr(string opd, string kind)
        {
            Expr baseExpr = Il2St.OperandToExpr(opd, Ctx);
            string baseStr = baseExpr.ToString();
            var key = (kind, baseStr);
            if (!Ctx.EdgeTrigs.ContainsKey(key))
            {
                string safe = NonWordRe.Replace(baseStr, "_").Trim('_').ToLowerInvariant();
                string prefix = kind == "R" ? "rtrig" : "ftrig";
                Ctx.EdgeTrigs[key] = $"{prefix}_{safe}";
            }
            string trigName = Ctx.EdgeTrigs[key];
            return new TrigQ(trigName);
        }

        public void Ldp(string opd) { StartNewBlock(); Acc = EdgeExpr(opd, "R"); }
        public void Ldf(string opd) { StartNewBlock(); Acc = EdgeExpr(opd, "F"); }

        public void Andp(string opd)
        {
            if (Acc == null) throw new StackError("ANDP with empty accumulator");
            Acc = new And(Acc, EdgeExpr(opd, "R"));
        }

        public void Andf(string opd)
        {
            if (Acc == null) throw new StackError("ANDF with empty accumulator");
            Acc = new And(Acc, EdgeExpr(opd, "F"));
        }

        public void Orp(string opd)
        {
            if (Acc == null) throw new StackError("ORP with empty accumulator");
            Acc = new Or(Acc, EdgeExpr(opd, "R"));
        }

        public void Orf(string opd)
        {
            if (Acc == null) throw new StackError("ORF with empty accumulator");
            Acc = new Or(Acc, EdgeExpr(opd, "F"));
        }

        // ---- 比較接點運算(LD<= D0 K0 等)----

        /// <summary>把比較運算元(K12 或 D5)轉成 ST 項字串。對應 _cmp_term。</summary>
        private string CmpTerm(string t)
        {
            string tu = t.ToUpperInvariant();
            if (tu.StartsWith("K"))
                return int.Parse(tu.Substring(1), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            if (tu.StartsWith("D"))
            {
                int di = int.Parse(tu.Substring(1), CultureInfo.InvariantCulture);
                if (Ctx.DPtUsed.Contains(di))
                    throw new Il2StError($"Comparison cannot use D{di} (declared as TIME)");
                Ctx.DUsed.Add(di);
                return Il2St.SafeVarName($"d{di}");
            }
            throw new Il2StError($"Comparison operand must be K or D, got '{t}'");
        }

        public void LdCmp(string op, string a, string b)
        {
            StartNewBlock();
            Acc = new Cmp(op, CmpTerm(a), CmpTerm(b));
        }

        public void AndCmp(string op, string a, string b)
        {
            if (Acc == null) throw new StackError("AND<= with empty accumulator");
            Acc = new And(Acc, new Cmp(op, CmpTerm(a), CmpTerm(b)));
        }

        public void OrCmp(string op, string a, string b)
        {
            if (Acc == null) throw new StackError("OR<= with empty accumulator");
            Acc = new Or(Acc, new Cmp(op, CmpTerm(a), CmpTerm(b)));
        }
    }
}
