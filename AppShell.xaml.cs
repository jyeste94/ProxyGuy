namespace ProxyGuy
{
    public partial class AppShell : Shell
    {
        public AppShell(MainPage mainPage)
        {
            InitializeComponent();
            Workspace.Content = mainPage;
            Routing.RegisterRoute("CertificatePage", typeof(Views.CertificatePage));
            Routing.RegisterRoute("MapLocalPage", typeof(Views.MapLocalPage));
            Routing.RegisterRoute("SslProxyingPage", typeof(Views.SslProxyingPage));
            Routing.RegisterRoute("BreakpointPage", typeof(Views.BreakpointPage));
            Routing.RegisterRoute("PhpIntegrationPage", typeof(Views.PhpIntegrationPage));
        }
    }
}
