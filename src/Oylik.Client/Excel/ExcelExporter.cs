using ClosedXML.Excel;
using Oylik.Contracts.V2;
using Oylik.Core.Domain;

namespace Oylik.Client.Excel;

/// <summary>
/// TZ 5.8 (v2): <c>Oylik_2026-10.xlsx</c>, Лист1, aynan 8 ustun, real formulalar (F = ROUND(E×D; 0) — R2, H = F−G, JAMI — SUM), <c>#,##0</c>.
/// Ma'lumot — server <see cref="ExportDto"/>; fayl desktopda yoziladi. Eski qobiq uchun Oylik.Data dagi nusxa B2.8 gacha qoladi.
/// </summary>
public static class ExcelExporter
{
    public static readonly string[] Headers = ["№", "Оклад", "Ишчилар", "Сумма", "Кун", "Жами", "Аванс", "Колдик"];

    public static string DefaultFileName(MonthKey key) => $"Oylik_{key.Year:0000}-{key.Month:00}.xlsx";

    /// <param name="rows">Tartiblangan (va kerak bo'lsa tarmoq bo'yicha filtrlangan) qatorlar.</param>
    /// <param name="scheduleComment">H13.9: jadvalli qatorning Жами katagi izohi (UI tilida).</param>
    public static void Export(IEnumerable<ExportRowDto> rows, string path, Func<ExportRowDto, string>? scheduleComment = null)
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("Лист1");

        for (var c = 0; c < Headers.Length; c++)
            ws.Cell(1, c + 1).Value = Headers[c];
        var header = ws.Range(1, 1, 1, Headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.FromHtml("#F3F4F6");
        header.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        var r = 2;
        var no = 1;
        foreach (var line in rows)
        {
            ws.Cell(r, 1).Value = no++;
            ws.Cell(r, 2).Value = line.MonthlySalary;
            ws.Cell(r, 3).Value = line.FullName;
            if (line.CalcMode == CalcMode.Schedule)
            {
                // H13.9: Сумма va Кун bo'sh, Жами — qiymat (formula emas) + izoh; JAMI SUM'lari o'zgarmaydi
                ws.Cell(r, 6).Value = line.Total;
                if (scheduleComment?.Invoke(line) is { Length: > 0 } comment)
                    ws.Cell(r, 6).GetComment().AddText(comment);
            }
            else
            {
                ws.Cell(r, 4).Value = line.DailyRate;
                ws.Cell(r, 5).Value = line.DaysWorked;
                ws.Cell(r, 6).FormulaA1 = $"=ROUND(E{r}*D{r},0)"; // R2: so'mgacha, 0,5 yuqoriga — dastur bilan bir xil
            }
            ws.Cell(r, 7).Value = line.AdvanceTotal;
            ws.Cell(r, 8).FormulaA1 = $"=F{r}-G{r}";
            r++;
        }

        var last = r - 1;
        ws.Cell(r, 3).Value = "JAMI";
        foreach (var col in new[] { "E", "F", "G", "H" })
        {
            if (last >= 2)
                ws.Cell($"{col}{r}").FormulaA1 = $"=SUM({col}2:{col}{last})";
            else
                ws.Cell($"{col}{r}").Value = 0;
        }
        ws.Row(r).Style.Font.Bold = true;
        ws.Range(r, 1, r, Headers.Length).Style.Border.TopBorder = XLBorderStyleValues.Thin;

        ws.Range(2, 2, r, 2).Style.NumberFormat.Format = "#,##0";
        ws.Range(2, 4, r, 4).Style.NumberFormat.Format = "#,##0";
        ws.Range(2, 5, r, 5).Style.NumberFormat.Format = "0.##";
        ws.Range(2, 6, r, 8).Style.NumberFormat.Format = "#,##0";

        ws.Column(1).Width = 5;
        ws.Column(2).Width = 13;
        ws.Column(3).Width = 28;
        ws.Column(4).Width = 11;
        ws.Column(5).Width = 7;
        ws.Columns(6, 8).Width = 14;
        ws.SheetView.FreezeRows(1);

        workbook.SaveAs(path);
    }
}
