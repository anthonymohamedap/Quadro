using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace QuadroApp.Service
{
    using Microsoft.EntityFrameworkCore;
    using QuadroApp.Data;
    using QuadroApp.Model.DB;
    using QuadroApp.Service.Interfaces;
    using QuadroApp.Validation;

    public sealed class AfwerkingenService : IAfwerkingenService
    {
        private readonly IDbContextFactory<AppDbContext> _dbFactory;
        private readonly IAuthService _auth;

        public AfwerkingenService(IDbContextFactory<AppDbContext> dbFactory, IAuthService auth)
        {
            _dbFactory = dbFactory;
            _auth = auth;
        }

        public async Task<List<AfwerkingsGroep>> GetGroepenAsync()
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            return await db.AfwerkingsGroepen
                .AsNoTracking()
                .OrderBy(g => g.Code)
                .ToListAsync();
        }

        public async Task<List<Leverancier>> GetLeveranciersAsync()
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            return await db.Leveranciers
                .AsNoTracking()
                .OrderBy(l => l.Naam)
                .ToListAsync();
        }

        public async Task<List<AfwerkingsOptie>> GetOptiesAsync(int? groepId)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();

            var q = db.AfwerkingsOpties
                .AsNoTracking()
                .Include(o => o.Leverancier)
                .Include(o => o.AfwerkingsGroep)
                .Include(o => o.Varianten.Where(v => !v.IsGearchiveerd))
                .Where(o => !o.IsGearchiveerd);

            if (groepId.HasValue)
                q = q.Where(o => o.AfwerkingsGroepId == groepId.Value);

            return await q
                .OrderBy(o => o.Volgnummer)
                .ThenBy(o => o.Kleur)
                .ThenBy(o => o.Naam)
                .ToListAsync();
        }

        public async Task SaveOptieAsync(AfwerkingsOptie optie)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var bestaand = await db.AfwerkingsOpties.FirstOrDefaultAsync(x => x.Id == optie.Id && !x.IsGearchiveerd);
            if (bestaand is null)
                throw new System.InvalidOperationException("Afwerkingsoptie niet gevonden.");

            bestaand.AfwerkingsGroepId = optie.AfwerkingsGroepId;
            bestaand.Naam = optie.Naam.Trim();
            bestaand.Volgnummer = char.ToUpperInvariant(optie.Volgnummer);
            bestaand.Kleur = NormalizeKleur(optie.Kleur);
            bestaand.KostprijsPerM2 = optie.KostprijsPerM2;
            bestaand.WinstMarge = optie.WinstMarge;
            bestaand.AfvalPercentage = optie.AfvalPercentage;
            bestaand.VasteKost = optie.VasteKost;
            bestaand.WerkMinuten = optie.WerkMinuten;
            bestaand.LeverancierId = optie.LeverancierId;

            var familieleden = await db.AfwerkingsOpties
                .Where(x => x.AfwerkingsGroepId == bestaand.AfwerkingsGroepId
                    && x.Volgnummer == bestaand.Volgnummer
                    && x.Id != bestaand.Id
                    && !x.IsGearchiveerd)
                .ToListAsync();

            foreach (var familielid in familieleden)
            {
                familielid.KostprijsPerM2 = bestaand.KostprijsPerM2;
                familielid.WinstMarge = bestaand.WinstMarge;
                familielid.AfvalPercentage = bestaand.AfvalPercentage;
                familielid.VasteKost = bestaand.VasteKost;
                familielid.WerkMinuten = bestaand.WerkMinuten;
            }

            await db.SaveChangesAsync();
        }

        public async Task<AfwerkingsOptie> CreateNieuweOptieAsync(int groepId)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();

            var gebruikt = await db.AfwerkingsOpties
                .Where(o => o.AfwerkingsGroepId == groepId && !o.IsGearchiveerd)
                .Select(o => o.Volgnummer)
                .ToListAsync();

            var next = AfwerkingsOptieValidator.VrijVolgnummer(gebruikt)
                ?? throw new InvalidOperationException(
                    "Alle volgnummers (1-9 en A-K) van deze groep zijn in gebruik. Verwijder eerst een optie.");

            var nieuw = new AfwerkingsOptie
            {
                AfwerkingsGroepId = groepId,
                Naam = "Nieuwe optie",
                Volgnummer = next,
                Kleur = "Standaard",
                WinstMarge = 0.25m,
                AfvalPercentage = 0m
            };



            db.AfwerkingsOpties.Add(nieuw);
            await db.SaveChangesAsync();

            return nieuw;
        }


        /// <inheritdoc/>
        public async Task<int> CountGebruikAsync(int optieId)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            // Check all 6 FK columns on OfferteRegel that can reference an AfwerkingsOptie.
            return await db.OfferteRegels.CountAsync(r =>
                r.GlasId           == optieId ||
                r.PassePartout1Id  == optieId ||
                r.PassePartout2Id  == optieId ||
                r.DiepteKernId     == optieId ||
                r.OpklevenId       == optieId ||
                r.RugId            == optieId);
        }

        /// <inheritdoc/>
        public async Task DeleteOptieAsync(AfwerkingsOptie optie)
        {
            // P3: afwerkingsopties zijn prijs-masterdata → zelfde recht als prijzen wijzigen.
            _auth.VereisPermissie(Security.Permissie.PrijzenWijzigen);

            await using var db = await _dbFactory.CreateDbContextAsync();

            var dbOptie = await db.AfwerkingsOpties.FindAsync(optie.Id);
            if (dbOptie is null) return;

            // Soft delete: optie archiveren + cascade naar alle varianten.
            // De guard op "in gebruik in offertes" vervalt: gearchiveerde opties
            // blijven als soft-referentie geldig in bestaande OfferteRegels.
            dbOptie.IsGearchiveerd = true;

            // Cascade soft delete naar varianten via ExecuteUpdate (één DB-roundtrip).
            await db.AfwerkingsVarianten
                .Where(v => v.AfwerkingsOptieId == optie.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(v => v.IsGearchiveerd, true));

            await db.SaveChangesAsync();
        }

        // ── Variant management ────────────────────────────────────────────────

        public async Task<List<AfwerkingsVariant>> GetVariantenAsync(int optieId)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            return await db.AfwerkingsVarianten
                .AsNoTracking()
                .Where(v => v.AfwerkingsOptieId == optieId && !v.IsGearchiveerd)
                .OrderByDescending(v => v.IsStandaard)
                .ThenBy(v => v.Beschrijving)
                .ToListAsync();
        }

        public async Task<AfwerkingsVariant> SaveVariantAsync(AfwerkingsVariant variant)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();

            if (variant.Id == 0)
            {
                db.AfwerkingsVarianten.Add(variant);
                await db.SaveChangesAsync();
                return variant;
            }

            var bestaand = await db.AfwerkingsVarianten.FindAsync(variant.Id);
            if (bestaand is null)
                throw new InvalidOperationException($"Variant {variant.Id} niet gevonden.");

            bestaand.Beschrijving = variant.Beschrijving?.Trim() ?? string.Empty;
            bestaand.Kleur        = variant.Kleur?.Trim();
            bestaand.VariantCode  = variant.VariantCode?.Trim();
            bestaand.IsStandaard  = variant.IsStandaard;
            bestaand.IsActief     = variant.IsActief;

            await db.SaveChangesAsync();
            return bestaand;
        }

        public async Task DeleteVariantAsync(int variantId)
        {
            _auth.VereisPermissie(Security.Permissie.PrijzenWijzigen);

            await using var db = await _dbFactory.CreateDbContextAsync();
            var v = await db.AfwerkingsVarianten.FindAsync(variantId);
            if (v is not null)
            {
                db.AfwerkingsVarianten.Remove(v);
                await db.SaveChangesAsync();
            }
        }

        private static string NormalizeKleur(string? kleur)
            => string.IsNullOrWhiteSpace(kleur) ? "Standaard" : kleur.Trim();
    }

}
