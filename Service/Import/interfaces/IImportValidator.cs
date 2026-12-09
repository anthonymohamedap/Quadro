using QuadroApp.Data;
using QuadroApp.Model.Import;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace QuadroApp.Service.Import;

public interface IImportValidator<T>
{
    Task ValidateAsync(ImportRowResult<T> row, AppDbContext db, CancellationToken ct);
    Task VulVoorstelAanAsync(IReadOnlyList<ImportRowResult<T>> rijen, AppDbContext db, CancellationToken ct)
        => Task.CompletedTask;
}
