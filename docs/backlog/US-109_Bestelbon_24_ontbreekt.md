# US-109 · Bestelbon 24 (verzet en betaald) ontbrak in het overzicht (backlog)

**Status:** backlog. De oorzaak is nog onbekend.

## Aanleiding

Gesprek bij Quadro 10/12/2026: bestelbon nr. 24 was verzet en daarna betaald. Daarna stond hij niet meer in het overzicht. Uit het gesprek blijkt niet zeker welk scherm het was; waarschijnlijk de lijst Bestelbonnen.

## Wat we al weten

- In de code verdwijnt een bon niet uit die lijsten:
  - `VerkoopOverzichtService` toont alle offertes;
  - `OffertesLijstViewModel` toont alles bij "Alle fases";
  - `BestelbonnenViewModel` toont alle bestelbonnen en filtert enkel op tekst.
- De oorzaak zit dus waarschijnlijk in de gegevens van die ene verkoop: de status, een annulatie, of een tweede bon.

## Volgende stap

1. Draai [`diagnose/bestelbon-24.sql`](diagnose/bestelbon-24.sql) alleen-lezen op de productiedatabase.
2. Noteer in welk scherm de bon ontbrak en met welke filter.
3. Reproduceer dit daarna lokaal met SQLite en schrijf er een test voor.
