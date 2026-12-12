namespace Dms.IntegrationTests.Infrastructure;

/// <summary>Beispieldokumente; Marker steuern die Antworten von <see cref="StubOllama"/>.</summary>
public static class SampleDocuments
{
    public const string Invoice = """
        Heizungsbau Schmidt GmbH
        Musterweg 1, 12345 Musterstadt
        Rechnung
        Rechnungsnummer: RE-2024-0815
        Rechnungsdatum: 05.03.2024
        Fälligkeitsdatum: 19.03.2024
        Wartung der Gasheizung
        Arbeitskosten 200,00 €
        Material 38,00 €
        Gesamtbetrag 238,00 €
        IBAN DE89 3704 0044 0532 0130 00
        """;

    /// <summary>Enthält weder Beträge noch Rechnungsnummer noch IBAN – alles, was das Modell dazu liefert, ist erfunden.</summary>
    public const string InsurancePolicy = """
        Versicherungsschein
        Hausratversicherung
        Versicherungsnehmer: Max Mustermann
        Versicherungsbeginn: 01.01.2024
        Die Police gilt für den Hausrat in der Wohnung am Lindenplatz.
        """;

    public const string ElectricityContract = """
        Stadtwerke Musterstadt
        Stromliefervertrag
        Ihr neuer Energietarif gilt ab 01.04.2024.
        Der monatliche Abschlag beträgt 85,00 €.
        """;
}
