-- Alleen lezen: toestand van bestelbon / verkoop nr. 24 (punt 6 uit het gesprek van 10/12).
-- Uitvoeren in pgAdmin of psql op de productiedatabase. Er wordt niets gewijzigd.

-- 1. De bestelbon(nen) met nummer 24 en de bijhorende verkoop
SELECT b."Id" AS bon_id, b."BestelbonNummer", b."VolgNr", b."Status" AS bon_status,
       b."OfferteId", b."WerkBonId", b."TotaalInclBtw", b."VoorschotBedrag"
FROM "Bestelbonnen" b
WHERE b."BestelbonNummer" LIKE '%-24' OR b."BestelbonNummer" = 'V24' OR b."OfferteId" IN
      (SELECT "Id" FROM "Offertes" WHERE "OfferteNummer" = 24);

-- 2. De verkoop (offerte) en de werkbon
SELECT o."Id" AS offerte_id, o."OfferteNummer", o."Status" AS offerte_status, o."AfhaalDatum",
       o."VoorschotBedrag", o."GeannuleerdOp", w."Id" AS werkbon_id, w."Status" AS werkbon_status, w."AfhaalDatum" AS wb_afhaal
FROM "Offertes" o
LEFT JOIN "WerkBonnen" w ON w."OfferteId" = o."Id"
WHERE o."OfferteNummer" = 24
   OR o."Id" IN (SELECT "OfferteId" FROM "Bestelbonnen" WHERE "BestelbonNummer" LIKE '%-24');

-- 3. De planning (werktaken)
SELECT t."Id", t."WerkBonId", t."GeplandVan", t."GeplandTot"
FROM "WerkTaken" t
WHERE t."WerkBonId" IN (SELECT w."Id" FROM "WerkBonnen" w JOIN "Offertes" o ON o."Id" = w."OfferteId"
                        WHERE o."OfferteNummer" = 24
                           OR o."Id" IN (SELECT "OfferteId" FROM "Bestelbonnen" WHERE "BestelbonNummer" LIKE '%-24'));

-- 4. De betalingen en voorschotten
SELECT r."Id", r."Soort", r."BedragIncl", r."Datum", r."OfferteId", r."BestelbonId"
FROM "Ontvangsten" r
WHERE r."BestelbonId" IN (SELECT "Id" FROM "Bestelbonnen" WHERE "BestelbonNummer" LIKE '%-24')
   OR r."OfferteId" IN (SELECT "Id" FROM "Offertes" WHERE "OfferteNummer" = 24);
