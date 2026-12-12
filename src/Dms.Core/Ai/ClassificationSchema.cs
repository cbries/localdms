using System.Text.Json.Nodes;

namespace Dms.Core.Ai;

/// <summary>Erzeugt das JSON-Schema für strukturierte Ollama-Ausgaben (Parameter <c>format</c>).</summary>
public static class ClassificationSchema
{
    public const string NoTaxCategory = "keine";

    public static JsonObject Build(IReadOnlyCollection<string> documentTypes, IReadOnlyCollection<string> categories, IReadOnlyCollection<string> taxCategories)
    {
        static JsonObject NullableString(string description) => new()
        {
            ["type"] = new JsonArray("string", "null"),
            ["description"] = description,
        };
        static JsonObject NullableNumber(string description) => new()
        {
            ["type"] = new JsonArray("number", "null"),
            ["description"] = description,
        };
        static JsonObject Enum(IEnumerable<string> values, string description)
        {
            var array = new JsonArray();
            foreach (var v in values) array.Add(v);
            return new JsonObject { ["type"] = "string", ["enum"] = array, ["description"] = description };
        }

        var properties = new JsonObject
        {
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Kurzer, aussagekräftiger deutscher Titel ohne Datum und ohne Dateiendung" },
            ["document_type"] = Enum(documentTypes, "Dokumenttyp"),
            ["category"] = Enum(categories, "Passendste Kategorie"),
            ["category_suggestion"] = NullableString("Nur wenn keine Kategorie passt: kurzer Vorschlag für eine neue Kategorie, sonst null"),
            ["correspondent"] = NullableString("Absender/Aussteller (Firma, Behörde oder Person), ohne Rechtsformzusatz-Varianten; null wenn unklar"),
            ["recipient"] = NullableString("Empfänger, null wenn unklar"),
            ["document_date"] = NullableString("Dokument- bzw. Belegdatum YYYY-MM-DD oder null"),
            ["invoice_date"] = NullableString("Rechnungsdatum YYYY-MM-DD oder null"),
            ["service_date"] = NullableString("Leistungs- oder Lieferdatum YYYY-MM-DD oder null"),
            ["service_period"] = NullableString("Leistungszeitraum als Text (z. B. 01.01.2024 – 31.12.2024) oder null"),
            ["due_date"] = NullableString("Zahlungsfrist/Fälligkeit YYYY-MM-DD oder null"),
            ["payment_date"] = NullableString("Tatsächliches Zahlungsdatum YYYY-MM-DD nur wenn ausdrücklich genannt, sonst null"),
            ["contract_end"] = NullableString("Vertragsende/Kündigungstermin YYYY-MM-DD oder null"),
            ["invoice_number"] = NullableString("Rechnungsnummer exakt wie im Text oder null"),
            ["contract_number"] = NullableString("Vertrags-/Policen-/Versicherungsnummer exakt wie im Text oder null"),
            ["customer_number"] = NullableString("Kundennummer exakt wie im Text oder null"),
            ["amount_gross"] = NullableNumber("Bruttobetrag/Gesamtbetrag als Zahl oder null"),
            ["amount_net"] = NullableNumber("Nettobetrag als Zahl oder null"),
            ["amount_tax"] = NullableNumber("Umsatzsteuerbetrag als Zahl oder null"),
            ["amount_paid"] = NullableNumber("Tatsächlich gezahlter Betrag nur wenn ausdrücklich genannt, sonst null"),
            ["labor_costs"] = NullableNumber("Arbeitskosten (Lohnanteil) laut Rechnung oder null"),
            ["material_costs"] = NullableNumber("Materialkosten laut Rechnung oder null"),
            ["currency"] = NullableString("ISO-Währung, z. B. EUR, oder null"),
            ["iban"] = NullableString("IBAN des Zahlungsempfängers exakt wie im Text oder null"),
            ["tags"] = new JsonObject
            {
                ["type"] = "array", ["maxItems"] = 6,
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Bis zu 6 kurze deutsche Schlagwörter (z. B. Heizung, Kfz, Kinder)",
            },
            ["summary"] = NullableString("Sachliche Zusammenfassung in 1–3 Sätzen auf Deutsch"),
            ["tax_relevant"] = new JsonObject { ["type"] = "boolean", ["description"] = "Könnte für eine private deutsche Steuererklärung relevant sein" },
            ["tax_category"] = Enum([.. taxCategories, NoTaxCategory], "Potenzielle steuerliche Kategorie oder 'keine'"),
            ["tax_reason"] = NullableString("Kurze sachliche Begründung der möglichen Steuerrelevanz oder null"),
            ["tax_year"] = new JsonObject { ["type"] = new JsonArray("integer", "null"), ["description"] = "Vorgeschlagenes Steuerjahr oder null" },
            ["property_reference"] = NullableString("Zugehörige Immobilie/Adresse, falls erkennbar, sonst null"),
            ["person_reference"] = NullableString("Betroffene Person, falls erkennbar, sonst null"),
            ["confidence"] = new JsonObject { ["type"] = "number", ["description"] = "Gesamtsicherheit zwischen 0 und 1" },
            ["uncertain_fields"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Namen der Felder, deren Werte unsicher sind",
            },
        };
        var required = new JsonArray();
        foreach (var key in properties.Select(p => p.Key)) required.Add(key);
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false,
        };
    }
}
