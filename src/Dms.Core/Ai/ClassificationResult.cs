using System.Text.Json.Serialization;

namespace Dms.Core.Ai;

/// <summary>Rohantwort des Sprachmodells gemäß <see cref="ClassificationSchema"/>. Alle Werte sind unbestätigte Vorschläge.</summary>
public sealed class ClassificationResult
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("document_type")] public string? DocumentType { get; set; }
    [JsonPropertyName("category")] public string? Category { get; set; }
    [JsonPropertyName("category_suggestion")] public string? CategorySuggestion { get; set; }
    [JsonPropertyName("correspondent")] public string? Correspondent { get; set; }
    [JsonPropertyName("recipient")] public string? Recipient { get; set; }
    [JsonPropertyName("document_date")] public string? DocumentDate { get; set; }
    [JsonPropertyName("invoice_date")] public string? InvoiceDate { get; set; }
    [JsonPropertyName("service_date")] public string? ServiceDate { get; set; }
    [JsonPropertyName("service_period")] public string? ServicePeriod { get; set; }
    [JsonPropertyName("due_date")] public string? DueDate { get; set; }
    [JsonPropertyName("payment_date")] public string? PaymentDate { get; set; }
    [JsonPropertyName("contract_end")] public string? ContractEnd { get; set; }
    [JsonPropertyName("invoice_number")] public string? InvoiceNumber { get; set; }
    [JsonPropertyName("contract_number")] public string? ContractNumber { get; set; }
    [JsonPropertyName("customer_number")] public string? CustomerNumber { get; set; }
    [JsonPropertyName("amount_gross")] public decimal? AmountGross { get; set; }
    [JsonPropertyName("amount_net")] public decimal? AmountNet { get; set; }
    [JsonPropertyName("amount_tax")] public decimal? AmountTax { get; set; }
    [JsonPropertyName("amount_paid")] public decimal? AmountPaid { get; set; }
    [JsonPropertyName("labor_costs")] public decimal? LaborCosts { get; set; }
    [JsonPropertyName("material_costs")] public decimal? MaterialCosts { get; set; }
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    [JsonPropertyName("iban")] public string? Iban { get; set; }
    [JsonPropertyName("tags")] public List<string>? Tags { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("tax_relevant")] public bool? TaxRelevant { get; set; }
    [JsonPropertyName("tax_category")] public string? TaxCategory { get; set; }
    [JsonPropertyName("tax_reason")] public string? TaxReason { get; set; }
    [JsonPropertyName("tax_year")] public int? TaxYear { get; set; }
    [JsonPropertyName("property_reference")] public string? PropertyReference { get; set; }
    [JsonPropertyName("person_reference")] public string? PersonReference { get; set; }
    [JsonPropertyName("confidence")] public double? Confidence { get; set; }
    [JsonPropertyName("uncertain_fields")] public List<string>? UncertainFields { get; set; }
}

/// <summary>Bekannte Feldschlüssel (stabil, werden in der Datenbank gespeichert).</summary>
public static class FieldKeys
{
    public const string Title = "title";
    public const string DocumentType = "document_type";
    public const string Category = "category";
    public const string Correspondent = "correspondent";
    public const string Recipient = "recipient";
    public const string DocumentDate = "document_date";
    public const string InvoiceDate = "invoice_date";
    public const string ServiceDate = "service_date";
    public const string ServicePeriod = "service_period";
    public const string DueDate = "due_date";
    public const string PaymentDate = "payment_date";
    public const string ContractEnd = "contract_end";
    public const string InvoiceNumber = "invoice_number";
    public const string ContractNumber = "contract_number";
    public const string CustomerNumber = "customer_number";
    public const string AmountGross = "amount_gross";
    public const string AmountNet = "amount_net";
    public const string AmountTax = "amount_tax";
    public const string AmountPaid = "amount_paid";
    public const string LaborCosts = "labor_costs";
    public const string MaterialCosts = "material_costs";
    public const string Currency = "currency";
    public const string Iban = "iban";
    public const string Tags = "tags";
    public const string Summary = "summary";
    public const string TaxRelevant = "tax_relevant";
    public const string TaxCategory = "tax_category";
    public const string TaxReason = "tax_reason";
    public const string TaxYear = "tax_year";
    public const string PropertyReference = "property_reference";
    public const string PersonReference = "person_reference";

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        [Title] = "Titel", [DocumentType] = "Dokumenttyp", [Category] = "Kategorie", [Correspondent] = "Absender",
        [Recipient] = "Empfänger", [DocumentDate] = "Dokumentdatum", [InvoiceDate] = "Rechnungsdatum", [ServiceDate] = "Leistungsdatum",
        [ServicePeriod] = "Leistungszeitraum", [DueDate] = "Zahlungsfrist", [PaymentDate] = "Zahlungsdatum", [ContractEnd] = "Vertragsende",
        [InvoiceNumber] = "Rechnungsnummer", [ContractNumber] = "Vertragsnummer", [CustomerNumber] = "Kundennummer",
        [AmountGross] = "Bruttobetrag", [AmountNet] = "Nettobetrag", [AmountTax] = "Umsatzsteuer", [AmountPaid] = "Gezahlter Betrag",
        [LaborCosts] = "Arbeitskosten", [MaterialCosts] = "Materialkosten", [Currency] = "Währung", [Iban] = "IBAN", [Tags] = "Tags",
        [Summary] = "Zusammenfassung", [TaxRelevant] = "Steuerlich relevant", [TaxCategory] = "Steuerkategorie", [TaxReason] = "Steuerbegründung",
        [TaxYear] = "Steuerjahr", [PropertyReference] = "Immobilie", [PersonReference] = "Person",
    };

    public static string Label(string key) => Labels.TryGetValue(key, out var label) ? label : key;

    public static readonly IReadOnlySet<string> DateFields = new HashSet<string> { DocumentDate, InvoiceDate, ServiceDate, DueDate, PaymentDate, ContractEnd };
    public static readonly IReadOnlySet<string> AmountFields = new HashSet<string> { AmountGross, AmountNet, AmountTax, AmountPaid, LaborCosts, MaterialCosts };
    public static readonly IReadOnlySet<string> NumberFields = new HashSet<string> { InvoiceNumber, ContractNumber, CustomerNumber };
}
