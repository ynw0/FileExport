using ClosedXML.Excel;

namespace FileExport.Server;

internal sealed record ImportAccount(int Row, string Login, string Password, bool Enabled, string[] Roles, string? Error, string FullName);
internal sealed record ImportAccountResult(int Row, string Login, string Status, string Message);

internal static class AccountImport
{
    private static readonly Dictionary<string,string> RoleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["申请人"]="Applicant", ["审批人"]="Approver", ["管理员"]="Admin", ["审计员"]="Auditor",
        ["Applicant"]="Applicant", ["Approver"]="Approver", ["Admin"]="Admin", ["Auditor"]="Auditor"
    };

    internal static byte[] Template()
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("账号");
        string[] headers = ["账号","角色","是否启用","密码","姓名"];
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Row(1).Style.Fill.BackgroundColor = XLColor.FromHtml("#E3E9E5");
        sheet.Column(1).Width = 26;
        sheet.Column(2).Width = 30;
        sheet.Column(3).Width = 16;
        sheet.Column(5).Width = 20;
        sheet.Column(4).Width = 24;
        sheet.Column(1).Style.NumberFormat.Format = "@";
        sheet.Column(4).Style.NumberFormat.Format = "@";
        sheet.SheetView.FreezeRows(1);
        var help = book.Worksheets.Add("填写说明");
        string[] instructions = [
            "在“账号”工作表填写，每行一个账号，第一行为表头。",
            "账号必填。建议使用文本格式，保留工号前面的零。",
            "角色可填写申请人、审批人、管理员、审计员；多个角色用逗号或顿号分隔。留空为申请人。",
            "是否启用：填写是或否，留空为是。",
            "密码留空使用 123456；也可以填写自定义密码。请勿长期使用默认密码。",
            "已有账号自动跳过，不修改原密码和权限。"
        ];
        for (int i = 0; i < instructions.Length; i++) help.Cell(i + 1,1).Value = instructions[i];
        help.Column(1).Width = 108;
        using var output = new MemoryStream();
        book.SaveAs(output);
        return output.ToArray();
    }

    internal static List<ImportAccount> Read(Stream input)
    {
        using var book = new XLWorkbook(input);
        var sheet = book.Worksheets.First();
        var columns = new Dictionary<string,int>(StringComparer.Ordinal);
        var headerRow = sheet.FirstRowUsed();
        if (headerRow is null) throw new InvalidDataException("Excel 没有表头。");
        foreach (var cell in headerRow.CellsUsed())
        {
            string header = cell.GetString().Trim().ToLowerInvariant();
            string? key = header switch
            {
                "账号" or "用户名" or "登录名" or "工号" or "login" or "username" => "login",
                "姓名" or "fullname" => "name",
                "角色" or "角色权限" or "role" or "roles" => "role",
                "是否启用" or "启用" or "状态" or "enabled" => "enabled",
                "密码" or "初始密码" or "password" => "password",
                _ => null
            };
            if (key is not null && !columns.TryAdd(key, cell.Address.ColumnNumber))
                throw new InvalidDataException("Excel 表头有重复列：" + cell.GetString());
        }
        if (!columns.ContainsKey("login")) throw new InvalidDataException("Excel 缺少“账号”列。");
        int last = sheet.LastRowUsed()!.RowNumber();
        if (last - headerRow.RowNumber() > 5000) throw new InvalidDataException("每次最多导入 5000 行账号。");
        var result = new List<ImportAccount>();
        for (int row = headerRow.RowNumber() + 1; row <= last; row++)
        {
            IXLCell? Cell(string key) => columns.TryGetValue(key, out int column) ? sheet.Cell(row, column) : null;
            string ReadCell(string key) => Cell(key) is { } cell && !cell.HasFormula
                ? cell.GetFormattedString(System.Globalization.CultureInfo.InvariantCulture) : "";
            string login = ReadCell("login").Trim();
            string role = ReadCell("role").Trim();
            string enabled = ReadCell("enabled").Trim();
            string password = ReadCell("password");
            bool formula = columns.Values.Any(column => sheet.Cell(row, column).HasFormula);
            if (!formula && login.Length == 0 && role.Length == 0 && enabled.Length == 0 && password.Length == 0) continue;
            string? error = null;
            if (formula) error = "账号信息必须为实际值，不能使用公式。";
            else if (login.Length is < 1 or > 120 || login.Contains(':') || login.Any(char.IsControl))
                error = "账号为空或格式无效。";
            else if (!PasswordPolicy.IsValid(password, allowEmpty: true)) error = "密码超过 256 个字符。";
            string[] roles = ["Applicant"];
            if (role.Length > 0)
            {
                string[] values = role.Split([',','，','、',';','；','/','|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (values.Length == 0 || values.Any(value => !RoleNames.ContainsKey(value)))
                    error ??= "角色无效，请填写申请人、审批人、管理员或审计员。";
                else roles = values.Select(value => RoleNames[value]).Distinct().ToArray();
            }
            bool active = true;
            switch (enabled.ToLowerInvariant())
            {
                case "": case "是": case "启用": case "已启用": case "true": case "1": case "yes": break;
                case "否": case "停用": case "已停用": case "false": case "0": case "no": active = false; break;
                default: error ??= "是否启用请填写是或否。"; break;
            }
            var fullName = ReadCell("name").Trim();
            if (fullName.Length > 80 || fullName.Any(char.IsControl)) error ??= "姓名格式无效。";
            result.Add(new(row, login, password, active, roles, error, fullName));
        }
        if (result.Count == 0) throw new InvalidDataException("Excel 中没有待导入的账号。");
        return result;
    }
}
