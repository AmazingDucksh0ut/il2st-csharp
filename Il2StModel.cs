// ============================================================================
// Il2StModel.cs
// 路徑:Assets/Scripts/Transpiler/Il2StModel.cs
// 說明:C# 版轉譯器的資料模型 — 移植自 il2st.py 的 dataclass / class 定義。
//       本檔對應 Python 原始碼的:
//         2. Exceptions / 3. Instr / 5. Expr 樹 / 6. Context / 9. Statement /
//         11. STLBlock
//
// 【移植原則】逐位元組等價(byte-for-byte)。每個 Expr 的 ToString() 必須產生
//   與 Python __str__ 完全相同的字串;Context 各欄位的型別與語意 1:1 對應。
//
// 【為何純 C#、不依賴 UnityEngine】
//   與 Python 一樣只用標準庫,核心翻譯器可單元測試、可在非 Unity 環境跑,
//   也便於論文「C# 等價版」論證。Unity 端只在按鈕接線層引用本命名空間。
// ============================================================================

using System;
using System.Collections.Generic;

namespace PLC.Transpiler
{
    // ------------------------------------------------------------------
    // 2. Exceptions(對應 Python class IL2STError 等)
    // ------------------------------------------------------------------

    /// <summary>基底錯誤類別(對應 IL2STError)。</summary>
    public class Il2StError : Exception
    {
        public Il2StError(string message) : base(message) { }
    }

    public class CsvParseError : Il2StError
    {
        public CsvParseError(string message) : base(message) { }
    }

    public class UnknownInstructionError : Il2StError
    {
        public UnknownInstructionError(string message) : base(message) { }
    }

    public class StackError : Il2StError
    {
        public StackError(string message) : base(message) { }
    }

    public class LintError : Il2StError
    {
        public LintError(string message) : base(message) { }
    }

    // ------------------------------------------------------------------
    // 3. Instr(對應 @dataclass Instr)
    // ------------------------------------------------------------------

    /// <summary>單一 IL 指令。</summary>
    public class Instr
    {
        public int Step;          // CSV 原始 step 編號
        public string Op;         // 大寫助記符
        public List<string> Args; // 原始運算元字串清單(保留大小寫)
        public int LineNo;        // CSV 列號(1-indexed),供錯誤訊息用

        public Instr(int step, string op, List<string> args, int lineNo)
        {
            Step = step;
            Op = op;
            Args = args;
            LineNo = lineNo;
        }

        public override string ToString()
        {
            return $"<{Step}: {Op} {string.Join(" ", Args)}>";
        }
    }

    // ------------------------------------------------------------------
    // 5. Expr 樹(布林運算式)
    // ------------------------------------------------------------------

    /// <summary>條件運算式基底類別。ToString() 對應 Python __str__。</summary>
    public abstract class Expr
    {
    }

    public class Var : Expr
    {
        public string Name;
        public Var(string name) { Name = name; }
        public override string ToString() => Name;
    }

    public class TimerQ : Expr
    {
        public string Name;
        public TimerQ(string name) { Name = name; }
        public override string ToString() => $"{Name}.Q";
    }

    public class CounterQ : Expr
    {
        public string Name;
        public CounterQ(string name) { Name = name; }
        public override string ToString() => $"{Name}.Q";
    }

    public class TrigQ : Expr
    {
        public string Name;   // 已是 R_TRIG/F_TRIG 實例名
        public TrigQ(string name) { Name = name; }
        public override string ToString() => $"{Name}.Q";
    }

    public class Const : Expr
    {
        public bool Val;
        public Const(bool val) { Val = val; }
        public override string ToString() => Val ? "TRUE" : "FALSE";
    }

    public class Not : Expr
    {
        public Expr E;
        public Not(Expr e) { E = e; }
        public override string ToString() => $"(NOT {E})";
    }

    public class And : Expr
    {
        public Expr A;
        public Expr B;
        public And(Expr a, Expr b) { A = a; B = b; }
        public override string ToString() => $"({A} AND {B})";
    }

    public class Or : Expr
    {
        public Expr A;
        public Expr B;
        public Or(Expr a, Expr b) { A = a; B = b; }
        public override string ToString() => $"({A} OR {B})";
    }

    /// <summary>比較運算式(LD= / LD&lt; 等)。</summary>
    public class Cmp : Expr
    {
        public string Op;   // '=', '<>', '<', '>', '<=', '>='
        public string A;    // 已渲染的項(如 'd0'、'5')
        public string B;
        public Cmp(string op, string a, string b) { Op = op; A = a; B = b; }
        public override string ToString() => $"({A} {Op} {B})";
    }

    // ------------------------------------------------------------------
    // 9. Statement(對應 @dataclass Statement)
    // ------------------------------------------------------------------

    /// <summary>
    /// 一條要輸出的 ST 敘述。順序有意義。
    /// scope 控制 STL 輸出時的擺放:
    ///   'arm'    — 留在 CASE arm / IF s_n THEN 區塊內(預設)
    ///   'always' — 拉到 CASE / IF 區塊外(每掃描跑)
    ///   'decode' — STL 區塊內的 Y/M 輸出;輸出階段把同目標的多條 decode
    ///              融合成單一 OR-of-conditions 指派,擺到 CASE 外。
    /// </summary>
    public class Statement
    {
        public string Kind;
        public string Text;
        public string Scope;
        public string TargetVar;   // 僅 'decode' 用
        public Expr CondExpr;      // 僅 'decode' 用

        public Statement(string kind, string text, string scope = "arm",
                         string targetVar = null, Expr condExpr = null)
        {
            Kind = kind;
            Text = text;
            Scope = scope;
            TargetVar = targetVar;
            CondExpr = condExpr;
        }
    }

    // ------------------------------------------------------------------
    // 11. STLBlock(對應 @dataclass STLBlock)
    // ------------------------------------------------------------------

    /// <summary>單一 STL 區塊。</summary>
    public class STLBlock
    {
        public int StateIndex;         // STL Sn 的 n
        public List<Instr> Instrs;     // 此區塊內的指令
        public List<int> SetsInBlock;  // 此區塊 SET 的 S 索引清單

        public STLBlock(int stateIndex, List<Instr> instrs, List<int> setsInBlock)
        {
            StateIndex = stateIndex;
            Instrs = instrs;
            SetsInBlock = setsInBlock;
        }
    }

    // ------------------------------------------------------------------
    // 6. Context(對應 @dataclass Context)
    // ------------------------------------------------------------------

    /// <summary>累積翻譯過程所有需宣告/收集之狀態。</summary>
    public class Context
    {
        public string ProgramName = "Prac";
        public int TaskMs = 20;

        // ---- Bools(located) ----
        public HashSet<int> XUsed = new HashSet<int>();
        public HashSet<int> YUsed = new HashSet<int>();
        public HashSet<int> MUsed = new HashSet<int>();
        public HashSet<int> SUsed = new HashSet<int>();
        // ---- INT(located) ----
        public HashSet<int> DUsed = new HashSet<int>();

        // ---- FB 實例 ----
        // 已 emit 過 resolve 佔位的 timer/counter 索引。不能用 timer_used/
        // counter_used 兼任,因為那兩個在「把 timer/counter 當接點讀」時也會被填。
        public HashSet<int> TimerPhEmitted = new HashSet<int>();
        public HashSet<int> CounterPhEmitted = new HashSet<int>();
        public HashSet<int> TimerUsed = new HashSet<int>();
        public HashSet<int> CounterUsed = new HashSet<int>();
        public Dictionary<int, string> RtrigForPls = new Dictionary<int, string>(); // m_index -> rtrig 實例名
        public Dictionary<int, string> FtrigForPlf = new Dictionary<int, string>(); // m_index -> ftrig 實例名
        // 計數器 CV 觀測鏡像(對應 Python cv_used;原始碼宣告但未實作,保留以對齊)
        public Dictionary<int, string> CvUsed = new Dictionary<int, string>();

        // 特殊繼電器
        public bool UseSm8000 = false;
        public bool UseSm8002 = false;
        public bool UseSm8013 = false;

        // STL 資料
        public List<STLBlock> StlBlocks = new List<STLBlock>();
        public bool ParallelStl = false;

        // 並聯模式下作 BOOL 用的 S 觀測旗標(對應 Python s_observation;未用,保留)
        public HashSet<int> SObservation = new HashSet<int>();

        // 每個計數器收集的 RST 條件(折入 CTU call)
        public Dictionary<int, List<string>> CounterResetConds = new Dictionary<int, List<string>>();
        // 計時器 PT 資訊(對應 Python timer_pt;原始碼宣告但未實際寫入,保留以對齊)
        public Dictionary<int, object> TimerPt = new Dictionary<int, object>();
        // 每個計時器索引的所有 (in_cond, pt_str) 配對。跨多步用時合併為單一 FB call。
        public Dictionary<int, List<(string cond, string pt)>> TimerCalls = new Dictionary<int, List<(string, string)>>();
        // 計時器「首次出現」順序,供首用時 emit。
        public Dictionary<int, string> TimerFirstUse = new Dictionary<int, string>();
        // 計數器
        public Dictionary<int, int> CounterPv = new Dictionary<int, int>();
        // 每個計數器索引的所有 (cu_cond, pv) 配對 — 合併為單一 CTU call。
        public Dictionary<int, List<(string cond, int pv)>> CounterCalls = new Dictionary<int, List<(string, int)>>();

        // 曾作為 OUT 目標的變數(canonical 名)
        public HashSet<string> BoolOutTargets = new HashSet<string>();
        // 曾作為 SET/RST 目標的變數(canonical 名)
        public HashSet<string> BoolLatched = new HashSet<string>();
        // 作為計時器 PT 用的 D 索引(OUT Tn Dx)。宣告為 TIME 而非 INT。
        public HashSet<int> DPtUsed = new HashSet<int>();

        // 邊緣偵測 FB 池。key=(kind 'R'|'F', operand_canonical_name);value=FB 實例名。
        public Dictionary<(string, string), string> EdgeTrigs = new Dictionary<(string, string), string>();

        // 自 RST Tn 收集的計時器重置條件。折入該 timer call 的 IN。
        public Dictionary<int, List<string>> TimerResetConds = new Dictionary<int, List<string>>();

        // 當一個計時器跨多 STL 步且 PT 不同時,建立專用 tn_pt : TIME 變數。
        public HashSet<string> TimerPtVars = new HashSet<string>();

        // ---- 動態屬性(對應 Python 在 ctx 上動態設的 _linear_state_map / _used)----
        public Dictionary<int, int> LinearStateMap = null;
        public bool LinearStateUsed = false;

        /// <summary>回傳運算元字串對應的 canonical ST 變數名。</summary>
        public string CanonicalForOperand(string opd)
        {
            var (prefix, idx, _) = Il2St.ParseOperand(opd);
            if (prefix == "SM")
            {
                if (idx == 8000) { UseSm8000 = true; return "TRUE"; }
                if (idx == 8002) { UseSm8002 = true; return "sm8002"; }
                if (idx == 8013) { UseSm8013 = true; return "sm8013"; }
                throw new Il2StError($"Unsupported special relay: SM{idx}");
            }
            if (prefix == "X") return Il2St.SafeVarName(Il2St.XyCanonicalName("X", idx));
            if (prefix == "Y") return Il2St.SafeVarName(Il2St.XyCanonicalName("Y", idx));
            if (prefix == "M") return Il2St.SafeVarName($"m{idx}");
            if (prefix == "S") return Il2St.SafeVarName($"s{idx}");
            if (prefix == "T") return Il2St.SafeVarName($"t{idx}");
            if (prefix == "C") return Il2St.SafeVarName($"c{idx}");
            if (prefix == "D") return Il2St.SafeVarName($"d{idx}");
            throw new Il2StError($"Cannot canonicalize operand: {opd}");
        }
    }
}
