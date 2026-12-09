using QuadroApp.Model.DB;
using System.Threading.Tasks;
using QuadroApp.Data;

namespace QuadroApp.Service.Interfaces;

public interface IBestelbonWorkflowService
{
    Task<Bestelbon> MaakBestelbonVanOfferteAsync(int offerteId);
    Task<Bestelbon> MaakBestelbonVanWerkBonAsync(int werkBonId);
    Task<Bestelbon?> GetBestelbonAsync(int bestelbonId);
    Task<Bestelbon?> GetBestelbonVoorOfferteAsync(int offerteId);
    Task MarkeerKlaarVoorExportAsync(int bestelbonId);
    Task MarkeerBetaaldAsync(int bestelbonId);
    Task SaveDraftAsync(Bestelbon bestelbon);
    Task HerberekenTotalenAsync(int bestelbonId);

    Task MaakVoorlopigeBestelbonBijBevestigingAsync(int offerteId);

    /// <summary>Bewaart de geplande taken samen met het definitieve nummer in dezelfde context.</summary>
    Task BewaarPlanningAsync(AppDbContext db, WerkBon werkBon);
}
