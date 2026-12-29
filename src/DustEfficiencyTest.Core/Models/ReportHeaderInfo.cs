namespace DustEfficiencyTest.Core.Models;

/// <summary>
/// 报表表头的用户可配置信息（Excel 与 PDF 共用）。
/// 默认值为当前报表上的固定文案，保证未配置或旧配置与原有输出一致。
/// </summary>
public sealed record ReportHeaderInfo(
    string CompanyNameChinese = "苏州布拉捷有限公司",
    string CompanyNameEnglish = "Suzhou BLG Co.,Ltd",
    string ProductNumber = "—",
    string ProductName = "",
    string Operator = "OP001",
    string TestNumberChinese = "",
    string TestNumberEnglish = "",
    string DepartmentChinese = "实验室",
    string DepartmentEnglish = "Laboratory")
{
    public static ReportHeaderInfo Default { get; } = new();

    public string EffectiveCompanyNameChinese =>
        string.IsNullOrWhiteSpace(CompanyNameChinese) ? Default.CompanyNameChinese : CompanyNameChinese.Trim();

    public string EffectiveCompanyNameEnglish =>
        string.IsNullOrWhiteSpace(CompanyNameEnglish) ? Default.CompanyNameEnglish : CompanyNameEnglish.Trim();

    public string EffectiveProductNumber =>
        string.IsNullOrWhiteSpace(ProductNumber) ? "—" : ProductNumber.Trim();

    public string EffectiveProductName => ProductName?.Trim() ?? string.Empty;

    /// <summary>报表上的「测试员」栏（界面中称为「作业员（测试员）」）。</summary>
    public string EffectiveOperator =>
        string.IsNullOrWhiteSpace(Operator) ? "—" : Operator.Trim();

    /// <summary>中文表「测试编号」：留空时沿用会话名称（原有行为）。</summary>
    public string EffectiveTestNumberChinese(string sessionName) =>
        string.IsNullOrWhiteSpace(TestNumberChinese) ? sessionName : TestNumberChinese.Trim();

    /// <summary>英文表「测试编号」：留空时沿用会话名称（原有行为）。</summary>
    public string EffectiveTestNumberEnglish(string sessionName) =>
        string.IsNullOrWhiteSpace(TestNumberEnglish) ? sessionName : TestNumberEnglish.Trim();

    public string EffectiveDepartmentChinese =>
        string.IsNullOrWhiteSpace(DepartmentChinese) ? Default.DepartmentChinese : DepartmentChinese.Trim();

    public string EffectiveDepartmentEnglish =>
        string.IsNullOrWhiteSpace(DepartmentEnglish) ? Default.DepartmentEnglish : DepartmentEnglish.Trim();

    public bool HasProductName => EffectiveProductName.Length > 0;
}
