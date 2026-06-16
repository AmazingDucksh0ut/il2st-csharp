# il2st (C#) — 三菱 FX 指令表 → OpenPLC ST 轉譯器（C# 版）

`il2st.py` 的 C# 等價實作。對相同的指令表輸入，產生與 Python 版**逐位元組相同**的 IEC 61131-3 結構化文字（ST）；此語言獨立性即論文第 5.4 節之印證（30 題輸出 SHA-256 與 Python 版完全一致）。

本程式為碩士論文《基於開源架構之 PLC 模擬器建構方法》（張永傑，國立彰化師範大學電機與機械科技學系，2026）之成果，對應論文第 3.5 節（轉譯方法）與第 5.4 節（C# 等價版）。

## 內容（7 個原始碼檔，namespace `PLC.Transpiler`）

| 檔案 | 職責 | 對應 il2st.py |
| --- | --- | --- |
| `Il2StCore.cs` | 主類別、常數、對外入口 `Convert()` | 常數／設定 |
| `Il2StModel.cs` | 資料模型：例外、`Instr`、`Expr` 樹、`Context`、`Statement` | 例外／模型／Context |
| `Il2StParse.cs` | CSV 解析、運算元命名與位址分配（含 GX Works3 匯出辨識） | 解析／位址分配 |
| `Il2StStackSim.cs` | 三菱 IL 堆疊機模擬器 | StackSim |
| `Il2StTranslate.cs` | 翻譯核心與各指令 emit 處理器 | translate／emit |
| `Il2StStl.cs` | 步進階梯狀態機（線性／並聯自動判別） | pre_scan_stl／STL |
| `Il2StAssemble.cs` | VAR 組裝、特殊繼電器合成、最終組裝、lint、啟動互鎖檢查 | build_var／assemble／lint |

`Il2St` 是分散於多檔的 `static partial class`，合起來即完整轉譯器。

## 使用方式

入口為 `PLC.Transpiler.Il2St.Convert`：

```csharp
using PLC.Transpiler;

string st = Il2St.Convert(csvText, programName: "Demo", taskMs: 20);
```

`csvText` 為三欄指令表內容（`step, instr, operand`，格式同 Python 版）。將這 7 個 `.cs` 檔加入你的 C# 或 Unity 專案即可呼叫；在本研究中，它整合於編寫介面的「匯出 ST」功能（論文 5.4.2）。

**無 Unity 相依**：僅使用 .NET 標準函式庫（`System`、`System.Linq`、`System.Text`、`System.Text.RegularExpressions` 等），可於一般 C# 專案直接使用。

## 與 Python 版的關係

本版與 Python 版（另以 `il2st-python` repo 釋出）為同一套轉譯邏輯的兩種實作。論文第 5.4 節以 30 題輸出**逐位元組相同**（每題 SHA-256 一致、二進位比對無差異）印證「轉譯邏輯獨立於實作語言」。

## 授權與來源

- 本程式以 **MIT License** 釋出（見 `LICENSE`）。
- 用於驗證之三十題實習，其題目出自教科書（石文傑、林家名、江宗霖，2021，《可程式控制器 PLC（含機電整合實務）》第四版，全華圖書，ISBN 978-986-5036-661-4），著作權屬原作者，**不在本開源範圍**。
