using System.Threading.Tasks;
using QuadroApp.ViewModels;
using WorkflowService.Tests.TestInfrastructure;
using Xunit;

namespace WorkflowService.Tests;

public sealed class AanmeldenTijdensOpstartTests
{
    [Fact]
    public async Task Aanmelden_bereikt_authenticatie_niet_voor_database_initialisatie()
    {
        var auth = new TestAuthService { LoginResultaat = "Database nog niet beschikbaar." };
        var vm = new MainWindowViewModel(new TestNavigationService(), new TestToastService(), auth);

        Assert.False(vm.LoginCommand.CanExecute(null));
        await vm.LoginCommand.ExecuteAsync(null);

        Assert.Equal(0, auth.Aanmeldpogingen);
        Assert.True(vm.IsLocked);
        Assert.Null(vm.LoginFout);
    }
}
