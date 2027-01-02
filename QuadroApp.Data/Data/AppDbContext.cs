using Microsoft.EntityFrameworkCore;
using System.Linq;
using QuadroApp.Model.DB;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace QuadroApp.Data
{
    public class AppDbContext : DbContext
    {
        public DbSet<TypeLijst> TypeLijsten => Set<TypeLijst>();
        public DbSet<KantKlaarKader> KantKlaarKaders => Set<KantKlaarKader>();
        public DbSet<Ontvangst> Ontvangsten => Set<Ontvangst>();   // US-66
        public DbSet<AfwerkingsGroep> AfwerkingsGroepen => Set<AfwerkingsGroep>();
        public DbSet<AfwerkingsOptie> AfwerkingsOpties => Set<AfwerkingsOptie>();
        public DbSet<AfwerkingsVariant> AfwerkingsVarianten => Set<AfwerkingsVariant>();
        public DbSet<Offerte> Offertes => Set<Offerte>();
        public DbSet<WerkBon> WerkBonnen => Set<WerkBon>();
        public DbSet<WerkTaak> WerkTaken => Set<WerkTaak>();
        public DbSet<OfferteRegel> OfferteRegels { get; set; } = default!;
        public DbSet<Instelling> Instellingen => Set<Instelling>();
        public DbSet<Gebruiker> Gebruikers => Set<Gebruiker>();
        public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
        public DbSet<FoutLog> FoutLogs => Set<FoutLog>();
        public DbSet<Leverancier> Leveranciers => Set<Leverancier>();
        public DbSet<LeverancierBestelling> LeverancierBestellingen => Set<LeverancierBestelling>();
        public DbSet<LeverancierBestelLijn> LeverancierBestelLijnen => Set<LeverancierBestelLijn>();
        public DbSet<VoorraadMutatie> VoorraadMutaties => Set<VoorraadMutatie>();
        public DbSet<VoorraadAlert> VoorraadAlerts => Set<VoorraadAlert>();

        public DbSet<Klant> Klanten => Set<Klant>();
        public DbSet<ImportSession> ImportSessions => Set<ImportSession>();
        public DbSet<ImportRowLog> ImportRowLogs => Set<ImportRowLog>();
        public DbSet<Bestelbon> Bestelbonnen => Set<Bestelbon>();
        public DbSet<BestelbonLijn> BestelbonLijnen => Set<BestelbonLijn>();
        public DbSet<GeblokkeerdeDag> GeblokkeerDagen => Set<GeblokkeerdeDag>();
        public DbSet<WerkBonArchief> WerkBonArchieven => Set<WerkBonArchief>();
        public DbSet<OfferteArchief> OfferteArchieven => Set<OfferteArchief>();


        public AppDbContext(DbContextOptions<AppDbContext> opties) : base(opties) { }

        protected override void OnModelCreating(ModelBuilder b)
        {
            base.OnModelCreating(b);

            // ── US-32: Gebruikers ────────────────────────────────────────────
            b.Entity<Gebruiker>().HasIndex(g => g.GebruikersNaam).IsUnique();

            // ── US-36: AuditLog (alleen-schrijven) ───────────────────────────
            b.Entity<AuditLog>().HasIndex(a => a.Tijdstip);
            b.Entity<AuditLog>().HasIndex(a => new { a.EntiteitType, a.EntiteitId });

            // ── FoutLogs: crashmeldingen, uniek op hash (geen dubbels) ───────
            b.Entity<FoutLog>().HasIndex(f => f.Hash).IsUnique();
            b.Entity<FoutLog>().HasIndex(f => f.Tijdstip);

            // ── Globale soft-delete query filters ────────────────────────────
            // Gebruik .IgnoreQueryFilters() als je gearchiveerde records wél nodig hebt.
            b.Entity<Klant>().HasQueryFilter(k => !k.IsGearchiveerd);
            b.Entity<TypeLijst>().HasQueryFilter(t => !t.IsGearchiveerd);
            b.Entity<KantKlaarKader>().HasQueryFilter(k => !k.IsGearchiveerd);
            b.Entity<Leverancier>().HasQueryFilter(l => !l.IsGearchiveerd);
            // AfwerkingsOptie en AfwerkingsVariant hebben bewust GEEN filter: een filter geldt ook voor Include,
            // waardoor een offerte, werkbon of PDF een gewiste afwerking (en haar prijs) kwijt was.
            // Keuzelijsten, beheer, import en export filteren daarom zelf op !IsGearchiveerd.
            b.Entity<LeverancierBestelLijn>().HasQueryFilter(l => !l.TypeLijst.IsGearchiveerd);
            b.Entity<VoorraadMutatie>().HasQueryFilter(m => !m.TypeLijst.IsGearchiveerd);
            // AfwerkingsGroep: nooit verwijderd, geen filter nodig.

            // TypeLijst entity
            b.Entity<TypeLijst>(entity =>
            {
                entity.Property(x => x.Artikelnummer).HasMaxLength(20);
                entity.Property(x => x.PrijsPerMeter).HasPrecision(10, 2);
                entity.Property(x => x.VasteKost).HasPrecision(10, 2);
                entity.Property(x => x.VoorraadMeter).HasPrecision(10, 2);
                entity.Property(x => x.GereserveerdeVoorraadMeter).HasPrecision(10, 2);
                entity.Property(x => x.InBestellingMeter).HasPrecision(10, 2);
                entity.Property(x => x.InventarisKost).HasPrecision(10, 2);
                entity.Property(x => x.MinimumVoorraad).HasPrecision(10, 2);
                entity.Property(x => x.HerbestelNiveauMeter).HasPrecision(10, 2);

                entity.HasOne(x => x.Leverancier)
                      .WithMany(l => l.TypeLijsten)
                      .HasForeignKey(x => x.LeverancierId)
                      .IsRequired(false)
                      .OnDelete(DeleteBehavior.SetNull);
            });


            // AfwerkingsGroep entity
            b.Entity<AfwerkingsGroep>(entity =>
            {
                entity.Property(x => x.Code).HasMaxLength(1);
                entity.Property(x => x.Naam).HasMaxLength(50);
            });

            // AfwerkingsOptie entity
            b.Entity<AfwerkingsOptie>(entity =>
            {
                entity.Property(x => x.Kleur).HasMaxLength(50);
                entity.Property(x => x.KostprijsPerM2).HasPrecision(10, 2);
                entity.Property(x => x.WinstMarge).HasPrecision(6, 3);
                entity.Property(x => x.AfvalPercentage).HasPrecision(5, 2);
                entity.Property(x => x.VasteKost).HasPrecision(10, 2);
                // Enkel zichtbare opties tellen mee: een verwijderde (gearchiveerde) optie blijft bestaan
                // voor oude offertes, maar mag haar volgnummer niet bezet houden. NOT werkt op beide databases.
                entity.HasIndex(x => new { x.AfwerkingsGroepId, x.Volgnummer, x.Kleur })
                      .IsUnique()
                      .HasFilter("NOT \"IsGearchiveerd\"");
                entity.HasOne(x => x.AfwerkingsGroep)
                      .WithMany(g => g.Opties)
                      .HasForeignKey(x => x.AfwerkingsGroepId)
                      .OnDelete(DeleteBehavior.Cascade);

                entity.HasOne(x => x.Leverancier)
                       .WithMany()
                      .HasForeignKey(x => x.LeverancierId)
                      .OnDelete(DeleteBehavior.SetNull);

                entity.HasMany(x => x.Varianten)
                      .WithOne(v => v.Optie)
                      .HasForeignKey(v => v.AfwerkingsOptieId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            // AfwerkingsVariant entity
            b.Entity<AfwerkingsVariant>(entity =>
            {
                entity.Property(x => x.Beschrijving).HasMaxLength(80);
                entity.Property(x => x.Kleur).HasMaxLength(20);
                entity.Property(x => x.VariantCode).HasMaxLength(10);
                entity.HasIndex(x => new { x.AfwerkingsOptieId, x.Beschrijving }).IsUnique();
            });


            b.Entity<Leverancier>(entity =>
            {
                entity.Property(x => x.Naam)
                    .HasMaxLength(3)
                    .IsRequired();
                entity.HasIndex(x => x.Naam).IsUnique();
            });

            b.Entity<LeverancierBestelling>(entity =>
            {
                entity.Property(x => x.BestelNummer).HasMaxLength(40).IsRequired();
                entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
                entity.Property(x => x.Opmerking).HasMaxLength(2000);
                entity.Property(x => x.AangemaaktDoor).HasMaxLength(100);
                // Leverancier is nullable na soft delete — SetNull zodat bestellingen
                // intact blijven wanneer een leverancier gearchiveerd wordt.
                entity.HasOne(x => x.Leverancier)
                    .WithMany(x => x.Bestellingen)
                    .HasForeignKey(x => x.LeverancierId)
                    .IsRequired(false)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            b.Entity<LeverancierBestelLijn>(entity =>
            {
                entity.Property(x => x.AantalMeterBesteld).HasPrecision(10, 2);
                entity.Property(x => x.AantalMeterOntvangen).HasPrecision(10, 2);
                entity.Property(x => x.RedenType).HasConversion<string>().HasMaxLength(40);
                entity.Property(x => x.Opmerking).HasMaxLength(2000);
                entity.HasOne(x => x.LeverancierBestelling)
                    .WithMany(x => x.Lijnen)
                    .HasForeignKey(x => x.LeverancierBestellingId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.TypeLijst)
                    .WithMany(x => x.LeverancierBestelLijnen)
                    .HasForeignKey(x => x.TypeLijstId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.WerkBon)
                    .WithMany()
                    .HasForeignKey(x => x.WerkBonId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            b.Entity<VoorraadMutatie>(entity =>
            {
                entity.Property(x => x.MutatieType).HasConversion<string>().HasMaxLength(30);
                entity.Property(x => x.AantalMeter).HasPrecision(10, 2);
                entity.Property(x => x.Referentie).HasMaxLength(120);
                entity.Property(x => x.Opmerking).HasMaxLength(2000);
                entity.HasOne(x => x.TypeLijst)
                    .WithMany(x => x.VoorraadMutaties)
                    .HasForeignKey(x => x.TypeLijstId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.WerkBon)
                    .WithMany()
                    .HasForeignKey(x => x.WerkBonId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasOne(x => x.WerkTaak)
                    .WithMany()
                    .HasForeignKey(x => x.WerkTaakId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasOne(x => x.LeverancierBestelLijn)
                    .WithMany(x => x.VoorraadMutaties)
                    .HasForeignKey(x => x.LeverancierBestelLijnId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            b.Entity<VoorraadAlert>(entity =>
            {
                entity.Property(x => x.AlertType).HasConversion<string>().HasMaxLength(40);
                entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.BronReferentie).HasMaxLength(120);
                entity.Property(x => x.Bericht).HasMaxLength(500);
                entity.HasOne(x => x.TypeLijst)
                    .WithMany(x => x.VoorraadAlerts)
                    .HasForeignKey(x => x.TypeLijstId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            b.Entity<Offerte>(entity =>
            {
                // Doorlopend zichtbaar offertenummer (zie OfferteNummering) — geen unique
                // constraint (in tegenstelling tot Bestelbon.BestelbonNummer), enkel voor snel opzoeken.
                entity.HasIndex(o => o.OfferteNummer);
                entity.Property(o => o.OverslaanReden).HasMaxLength(200);      // US-87
                entity.Property(o => o.AnnuleerReden).HasMaxLength(300);       // US-87

                entity.Property(o => o.SubtotaalExBtw).HasColumnType("decimal(18,2)");
                entity.Property(o => o.BtwBedrag).HasColumnType("decimal(18,2)");
                entity.Property(o => o.TotaalInclBtw).HasColumnType("decimal(18,2)");

                // Enum als string. Legacy-tolerant: oude rijen met "Gefactureerd"
                // (voor de hernoeming naar Besteld, US-51) worden bij het lezen
                // omgezet naar OfferteStatus.Besteld, zodat bestaande data intact blijft
                // zonder migratie. Nieuwe rijen schrijven "Besteld".
                entity.Property(o => o.Status)
                      .HasConversion(
                          v => v.ToString(),
                          v => v == "Gefactureerd"
                                   ? OfferteStatus.Besteld
                                   : System.Enum.Parse<OfferteStatus>(v))
                      .HasMaxLength(30);

                // Optioneel extra configuratie voor planning-velden
                entity.Property(o => o.GeplandeDatum);
                entity.Property(o => o.DeadlineDatum);
                entity.Property(o => o.GeschatteMinuten);

                // 1 Offerte ↔ 0..1 WerkBon
                entity.HasOne(o => o.WerkBon)
                      .WithOne(w => w.Offerte)
                      .HasForeignKey<WerkBon>(w => w.OfferteId)
                      .OnDelete(DeleteBehavior.Cascade);
            });

            b.Entity<ImportSession>(entity =>
            {
                entity.Property(x => x.EntityName).HasMaxLength(100);
                entity.Property(x => x.FileName).HasMaxLength(260);
                entity.Property(x => x.Status).HasMaxLength(50);
                entity.Property(x => x.ErrorMessage).HasMaxLength(4000);
            });

            b.Entity<ImportRowLog>(entity =>
            {
                entity.Property(x => x.Key).HasMaxLength(250);
                entity.Property(x => x.Message).HasMaxLength(2000);

                entity.HasOne(x => x.ImportSession)
                    .WithMany(x => x.RowLogs)
                    .HasForeignKey(x => x.ImportSessionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            b.Entity<Bestelbon>(entity =>
            {
                // US-38: BestelbonNummer expliciet uniek maken. (Jaar, VolgNr) is al uniek
                // via het [Index]-attribuut op de klasse; BestelbonNummer zelf was dat nog niet.
                entity.HasIndex(x => x.BestelbonNummer).IsUnique();

                entity.Property(x => x.BestelbonNummer).HasMaxLength(20).IsRequired();
                entity.Property(x => x.DocumentType).HasMaxLength(30).IsRequired();
                entity.Property(x => x.KlantNaam).HasMaxLength(200).IsRequired();
                entity.Property(x => x.KlantAdres).HasMaxLength(250);
                entity.Property(x => x.KlantBtwNummer).HasMaxLength(120);
                entity.Property(x => x.Opmerking).HasMaxLength(2000);
                entity.Property(x => x.AangenomenDoorInitialen).HasMaxLength(10);
                entity.Property(x => x.ExportPad).HasMaxLength(500);
                entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
                entity.Property(x => x.TotaalExclBtw).HasPrecision(18, 2);
                entity.Property(x => x.TotaalBtw).HasPrecision(18, 2);
                entity.Property(x => x.TotaalInclBtw).HasPrecision(18, 2);

                entity.HasOne(x => x.WerkBon)
                    .WithOne()
                    .HasForeignKey<Bestelbon>(x => x.WerkBonId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasOne(x => x.Offerte)
                    .WithOne()
                    .HasForeignKey<Bestelbon>(x => x.OfferteId)
                    .OnDelete(DeleteBehavior.Restrict);

                entity.HasMany(x => x.Lijnen)
                    .WithOne(x => x.Bestelbon)
                    .HasForeignKey(x => x.BestelbonId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            b.Entity<BestelbonLijn>(entity =>
            {
                entity.Property(x => x.Omschrijving).HasMaxLength(500).IsRequired();
                entity.Property(x => x.Eenheid).HasMaxLength(20);
                entity.Property(x => x.Aantal).HasPrecision(18, 2);
                entity.Property(x => x.PrijsExcl).HasPrecision(18, 2);
                entity.Property(x => x.BtwPct).HasPrecision(5, 2);
                entity.Property(x => x.TotaalExcl).HasPrecision(18, 2);
                entity.Property(x => x.TotaalBtw).HasPrecision(18, 2);
                entity.Property(x => x.TotaalIncl).HasPrecision(18, 2);
            });

            // ───────── WerkBon ─────────
            b.Entity<WerkBon>(entity =>
            {
                entity.Property(w => w.Status)
                      .HasConversion<string>()
                      .HasMaxLength(30);

                entity.Property(w => w.TotaalPrijsIncl).HasPrecision(10, 2);

                // Index op OfferteId heb je al via [Index] attribuut. :contentReference[oaicite:5]{index=5}  
            });

            // ───────── Ontvangst (US-66): centraal ontvangstenregister ─────────
            b.Entity<Ontvangst>(entity =>
            {
                entity.Property(x => x.Soort).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.Betaalwijze).HasConversion<string>().HasMaxLength(20);
                entity.Property(x => x.BedragIncl).HasPrecision(18, 2);
                entity.Property(x => x.Omschrijving).HasMaxLength(300);
                entity.Property(x => x.Aantal).HasPrecision(18, 2);
                entity.Property(x => x.PrijsPerStukIncl).HasPrecision(18, 2);
                entity.Property(x => x.KortingPct).HasPrecision(5, 2);
                entity.Property(x => x.AangemaaktDoor).HasMaxLength(100);
                entity.HasIndex(x => x.Datum);

                // Offerte/bestelbon verwijderd of gearchiveerd → ontvangst blijft (boekhouding), koppeling NULL.
                entity.HasOne(x => x.Offerte).WithMany().HasForeignKey(x => x.OfferteId).OnDelete(DeleteBehavior.SetNull);
                entity.HasOne(x => x.Bestelbon).WithMany().HasForeignKey(x => x.BestelbonId).OnDelete(DeleteBehavior.SetNull);
            });

            // ───────── WerkTaak ─────────
            b.Entity<WerkTaak>(entity =>
            {
                entity.Property(t => t.Omschrijving).HasMaxLength(200);
                entity.Property(t => t.Resource).HasMaxLength(80);
                entity.Property(t => t.BenodigdeMeter).HasPrecision(10, 2);
                entity.Property(t => t.VoorraadStatus).HasConversion<string>().HasMaxLength(20);
                entity.HasOne(t => t.LeverancierBestelLijn)
                    .WithMany()
                    .HasForeignKey(t => t.LeverancierBestelLijnId)
                    .OnDelete(DeleteBehavior.SetNull);
            });
            // OfferteRegel entity
            b.Entity<OfferteRegel>(entity =>
            {
                entity.Property(x => x.BreedteCm).HasPrecision(18, 2);
                entity.Property(x => x.HoogteCm).HasPrecision(18, 2);
                entity.Property(x => x.ExtraPrijs).HasPrecision(18, 2);
                entity.Property(x => x.Korting).HasPrecision(18, 2);
                entity.Property(x => x.KortingPct).HasPrecision(18, 2);   // US-63
                entity.Property(x => x.SubtotaalExBtw).HasPrecision(18, 2);
                entity.Property(x => x.BtwBedrag).HasPrecision(18, 2);
                entity.Property(x => x.TotaalInclBtw).HasPrecision(18, 2);

                // Parent
                entity.HasOne(r => r.Offerte)
                      .WithMany(o => o.Regels)
                      .HasForeignKey(r => r.OfferteId)
                      .OnDelete(DeleteBehavior.Cascade);

                // TypeLijst (optioneel, geen cascade)
                entity.HasOne(r => r.TypeLijst)
                      .WithMany()
                      .HasForeignKey(r => r.TypeLijstId)
                      .OnDelete(DeleteBehavior.NoAction);

                // US-53: InlegTypeLijst (optioneel, geen cascade — zelfde patroon als TypeLijst)
                entity.HasOne(r => r.InlegTypeLijst)
                      .WithMany()
                      .HasForeignKey(r => r.InlegTypeLijstId)
                      .OnDelete(DeleteBehavior.NoAction);

                // US-58: KantKlaarKader (optioneel, alternatief voor TypeLijst) — Restrict i.p.v.
                // NoAction zodat een kader nooit hard verwijderd kan worden zolang een offerte
                // ernaar verwijst (vandaar ook IsGearchiveerd i.p.v. hard delete op KantKlaarKader).
                entity.HasOne(r => r.KantKlaarKader)
                      .WithMany()
                      .HasForeignKey(r => r.KantKlaarKaderId)
                      .OnDelete(DeleteBehavior.Restrict);

                // 6× AfwerkingsOptie (allemaal NO ACTION om multiple cascade paths te vermijden)
                entity.HasOne(r => r.Glas)
                      .WithMany()
                      .HasForeignKey(r => r.GlasId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.PassePartout1)
                      .WithMany()
                      .HasForeignKey(r => r.PassePartout1Id)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.PassePartout2)
                      .WithMany()
                      .HasForeignKey(r => r.PassePartout2Id)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.DiepteKern)
                      .WithMany()
                      .HasForeignKey(r => r.DiepteKernId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.Opkleven)
                      .WithMany()
                      .HasForeignKey(r => r.OpklevenId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.Rug)
                      .WithMany()
                      .HasForeignKey(r => r.RugId)
                      .OnDelete(DeleteBehavior.NoAction);

                // 6× AfwerkingsVariant (optioneel, NO ACTION om multiple cascade paths te vermijden)
                entity.HasOne(r => r.GlasVariant)
                      .WithMany()
                      .HasForeignKey(r => r.GlasVariantId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.PassePartout1Variant)
                      .WithMany()
                      .HasForeignKey(r => r.PassePartout1VariantId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.PassePartout2Variant)
                      .WithMany()
                      .HasForeignKey(r => r.PassePartout2VariantId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.DiepteKernVariant)
                      .WithMany()
                      .HasForeignKey(r => r.DiepteKernVariantId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.OpklevenVariant)
                      .WithMany()
                      .HasForeignKey(r => r.OpklevenVariantId)
                      .OnDelete(DeleteBehavior.NoAction);

                entity.HasOne(r => r.RugVariant)
                      .WithMany()
                      .HasForeignKey(r => r.RugVariantId)
                      .OnDelete(DeleteBehavior.NoAction);
            });

            // ── REL-02: provider-specifieke optimistic concurrency ───────────
            // SQLite: byte[] RowVersion, opgehoogd door SaveChangesAsync (zie hieronder).
            // PostgreSQL onderhoudt een bytea-kolom NIET automatisch, dus daar gebruiken we de
            // systeemkolom xmin als concurrency-token. Zonder dit werkt de US-38 lost-update-
            // detectie niet op PostgreSQL (byte[] verandert nooit → conflict wordt nooit gezien).
            // Alleen de entiteiten die op SQLite écht een token hebben ([Timestamp]) krijgen xmin,
            // zodat het gedrag tussen beide providers identiek blijft.
            // A-04 (november 2026): ook Offerte en WerkTaak, en de versie is nu een gewone eigenschap
            // (PgVersie) in plaats van een shadow-property. Een shadow-xmin ging verloren als een scherm een
            // losgekoppelde kopie bewaarde (Attach + Modified, of de offerte-stub): de WHERE xmin = 0 trof
            // nooit een rij, waardoor bv. het bewaren van een lijst op PostgreSQL altijd faalde.
            var bewaakt = new[] { typeof(Bestelbon), typeof(TypeLijst), typeof(WerkBon), typeof(Offerte), typeof(WerkTaak) };
            if (Database.IsNpgsql())
            {
                foreach (var clrType in bewaakt)
                {
                    var et = b.Entity(clrType);
                    // De byte[]-kolom blijft bestaan (data-import kopieert per kolomnaam) maar is
                    // op PostgreSQL géén token meer; xmin neemt die rol over.
                    et.Property("RowVersion").IsConcurrencyToken(false).ValueGeneratedNever();

                    // De systeemkolom xmin, die PostgreSQL bij elke wijziging zelf ophoogt, als token.
                    // NB: de Npgsql-SQL-generator slaat de systeemkolom xmin over bij het aanmaken van
                    // tabellen en kolommen; in een migratie is ze enkel model-metadata.
                    et.Property(nameof(Offerte.PgVersie))
                      .HasColumnName("xmin")
                      .HasColumnType("xid")
                      .ValueGeneratedOnAddOrUpdate()
                      .IsConcurrencyToken();
                }
            }
            else
            {
                // SQLite: RowVersion is het token; PgVersie bestaat daar niet.
                foreach (var clrType in bewaakt)
                {
                    b.Entity(clrType).Ignore(nameof(Offerte.PgVersie));
                    // SQLite hoogt RowVersion zelf nooit op: de kolom bleef NULL en de controle "iemand
                    // anders heeft dit gewijzigd" werkte op SQLite dus nooit. Een verouderde kopie
                    // opslaan overschreef daar stil nieuwere gegevens, terwijl PostgreSQL (xmin) een fout
                    // gaf. Daarom hoogt SaveChangesAsync de versie nu zelf op (zie onderaan), zodat beide
                    // databases zich gelijk gedragen en de tests zulke fouten ook op SQLite vinden.
                    b.Entity(clrType).Property("RowVersion").IsConcurrencyToken().ValueGeneratedNever();
                }
            }
        }
        public override async Task<int> SaveChangesAsync(CancellationToken ct = default)
        {
            foreach (var e in ChangeTracker.Entries<WerkTaak>())
            {
                if (e.State is EntityState.Added or EntityState.Modified)
                {
                    // Houd model consistent
                    var start = e.Entity.GeplandVan;
                    e.Entity.GeplandTot = start.AddMinutes(Math.Max(1, e.Entity.DuurMinuten));
                }
            }

            foreach (var e in ChangeTracker.Entries<WerkBon>())
            {
                if (e.State == EntityState.Modified)
                    e.Entity.BijgewerktOp = DateTime.UtcNow;
            }

            // SQLite: nieuwe versie voor elke bewaakte rij die bewaard wordt (de oude versie blijft de
            // controlewaarde in de WHERE). Op PostgreSQL doet de database dat zelf via xmin.
            if (Database.IsSqlite())
                foreach (var e in ChangeTracker.Entries())
                    if (e.State is EntityState.Added or EntityState.Modified
                        && e.Metadata.FindProperty("RowVersion") is { } rv && rv.IsConcurrencyToken)
                        e.Property("RowVersion").CurrentValue = Guid.NewGuid().ToByteArray();

            // US-36: audit-records opbouwen vóór de save (old→new is dan bekend).
            var audit = AuditTrailWriter.BuildEntries(ChangeTracker);

            var result = await base.SaveChangesAsync(ct);

            if (audit.Count > 0)
            {
                try
                {
                    // Added-entiteiten hebben nu pas hun echte Id.
                    foreach (var p in audit)
                        if (p.WasAdded)
                            p.Log.EntiteitId = AuditTrailWriter.DescribeKey(p.Entry);

                    AuditLogs.AddRange(audit.Select(p => p.Log));
                    await base.SaveChangesAsync(ct);
                }
                catch
                {
                    // Audit mag een geslaagde hoofd-save nooit laten falen;
                    // in het slechtste geval ontbreekt één auditrij.
                }
            }

            return result;
        }


    }
}
