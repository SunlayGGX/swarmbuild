using System;

static class MonitorMain
{
    [STAThread]
    static int Main(string[] args) => Swarmbuild.MonitorApp.Run(args);
}
