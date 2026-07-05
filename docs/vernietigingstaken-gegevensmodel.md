# Gegevensmodel Definitie - Vernietigingstaken

Dit is de ontvangen gegevensmodeldefinitie voor het project. Deze definitie kan aan de AI-agents worden meegegeven om pagina's, formulieren, dashboards of andere UI-output te genereren.

## Originele Definitie In Tekst

Het gegevensmodel heeft de volgende entiteiten:

- Vernietigingstaak
- Gebruiker
- Bron

De entiteit Bron heeft attribuut Beschrijving met datatype text.
De entiteit Bron heeft attribuut Naam met datatype text.

De entiteit Gebruiker heeft attribuut Emailadres met datatype text.
De entiteit Gebruiker heeft attribuut Naam met datatype text.

De entiteit Vernietigingstaak heeft attribuut Aantekeningen met datatype text.
De entiteit Vernietigingstaak heeft attribuut Datum met datatype datum.
De entiteit Vernietigingstaak heeft attribuut Status met datatype text.

Vernietigingstaak heeft exact een Gebruiker met de rol Behandelaar.
Gebruikers hebben nul of meer Vernietigingstaken met de rol Behandelaar.

Vernietigingstaak heeft exact een Gebruiker met de rol Proceseigenaar.
Gebruikers hebben nul of meer Vernietigingstaken met de rol Proceseigenaar.

Vernietigingstaak heeft exact een Gebruiker met de rol Archivaris.
Gebruikers hebben nul of meer Vernietigingstaken met de rol Archivaris.

Vernietigingstaken hebben nul of meer Bronnen.
Bron heeft exact een Vernietigingstaak.

## JSON Voor De Generator

Gebruik deze JSON als `Model JSON` in de PoC wanneer je een vernietigingstaken-dashboard of andere pagina op basis van dit model wilt genereren.

```json
{
  "pageType": "dashboard",
  "domain": "archiefbeheer",
  "audience": "gemeente medewerker",
  "goal": "Beheer en review vernietigingstaken voor archiefbeheer",
  "primaryEntity": "Vernietigingstaak",
  "entities": [
    {
      "name": "Vernietigingstaak",
      "fields": [
        { "name": "Aantekeningen", "type": "text" },
        { "name": "Datum", "type": "date" },
        { "name": "Status", "type": "text" }
      ],
      "relationships": [
        { "target": "Gebruiker", "role": "Behandelaar", "cardinality": "exactly_one" },
        { "target": "Gebruiker", "role": "Proceseigenaar", "cardinality": "exactly_one" },
        { "target": "Gebruiker", "role": "Archivaris", "cardinality": "exactly_one" },
        { "target": "Bron", "role": "Bronnen", "cardinality": "zero_or_more" }
      ]
    },
    {
      "name": "Gebruiker",
      "fields": [
        { "name": "Emailadres", "type": "text" },
        { "name": "Naam", "type": "text" }
      ]
    },
    {
      "name": "Bron",
      "fields": [
        { "name": "Naam", "type": "text" },
        { "name": "Beschrijving", "type": "text" }
      ],
      "relationships": [
        { "target": "Vernietigingstaak", "cardinality": "exactly_one" }
      ]
    }
  ],
  "uiRequirements": [
    "Maak een operationeel dashboard, geen simpele entiteitenlijst",
    "Toon Vernietigingstaak als hoofdobject",
    "Maak KPI-kaarten voor Open, In behandeling, Wacht op akkoord en Afgerond",
    "Maak een tabel met vernietigingstaken",
    "Gebruik kolommen: Datum, Status, Behandelaar, Proceseigenaar, Archivaris en Aantal bronnen",
    "Voeg filters toe voor Status, Datum en Behandelaar",
    "Voeg een detailpaneel toe voor de geselecteerde vernietigingstaak",
    "Toon in het detailpaneel de bronnen met Naam en Beschrijving",
    "Voeg actieknoppen toe zoals Nieuwe taak, Review taak en Markeer als afgerond",
    "Gebruik realistische voorbeelddata in het Nederlands"
  ],
  "suggestedPages": [
    "Vernietigingstaken dashboard",
    "Nieuwe vernietigingstaak formulier",
    "Vernietigingstaak detailpagina",
    "Bronnenoverzicht"
  ]
}
```

## Config JSON Voor De Generator

Gebruik deze JSON als `Config JSON`.

```json
{
  "theme": "municipal",
  "primaryColor": "#123b66",
  "secondaryColor": "#0e5a8a",
  "layout": "sidebar dashboard",
  "style": "professional operational",
  "density": "compact",
  "language": "nl",
  "accessibility": "WCAG friendly",
  "visualRequirements": [
    "Gebruik een zakelijke overheidstijl",
    "Gebruik een sidebar of topnavigatie",
    "Gebruik duidelijke statusbadges",
    "Gebruik kaarten voor KPI's",
    "Gebruik een overzichtelijke datatabel",
    "Gebruik geen marketing hero layout",
    "Zorg dat het scherm voelt als een intern werksysteem voor medewerkers"
  ]
}
```
