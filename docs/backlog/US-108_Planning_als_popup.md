# US-108 · Plannen als pop-up na het bevestigen (backlog)

**Status:** backlog. Eerst PR #166 laten testen door Veerle en vragen of het vanzelf terugspringen naar de offerte goed werkt.

## Aanleiding

Gesprek bij Quadro 10/12/2026: aan de toonbank werkt Veerle in de volgorde prijs berekenen → plannen → voorschot ingeven → bestelbon afdrukken. PR #166 lost dat op door na het plannen van de laatste inlijsting vanzelf terug te springen naar de offerte (stap 1, bewerkbaar). Een alternatief is het plannen als pop-up te openen, zodat je de offerte nooit verlaat.

## Voorstel

- Na **Bevestigen → Werkbon** opent een groot venster met de planner (`WerkbonPlanner`, zelfde onderdeel als stap 2).
- Sluiten brengt je terug in de offerte, waar je stond: voorschot ingeven, nog aanpassen, bestelbon afdrukken.
- Stap 2 in het dossier blijft bestaan om later te herplannen, lijsten te bestellen en de productie te starten.

## Voor en tegen

| Voor | Tegen |
| --- | --- |
| Je verlaat de offerte nooit; geen sprong tussen stappen | Gaat in tegen de keuze van november (US-92/US-95: planningsvenster weg, plannen = stap 2) |
| Past bij "ik kijk even wanneer we het kunnen maken" aan de toonbank | Twee plekken om te plannen (pop-up en stap 2) |
| `WerkbonPlanner` en het haakje `PlanningOpenenNaBevestigen` bestaan al | De kalender (2 weken / maand) + inlijstingen vragen een groot venster |
| | Na het bevestigen staat de verkoop toch in stap 2: de offerte is dan "terug gekeken / aanpassen" |
| | Extra werk: nieuw venster, opslaan en afhaaldatum na sluiten, rendertool-scenario, tests |

## Beslissen

Na de test van PR #166 bij Veerle: blijft het springen, dan vervalt deze US. Vindt ze het springen verwarrend, dan plan + mock-up uitwerken voor de pop-up.
