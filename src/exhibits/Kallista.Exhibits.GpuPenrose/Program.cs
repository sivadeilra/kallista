namespace Kallista.Exhibits.GpuPenrose;

using Kallista.Gpu;

static class Program
{
    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new GpuSketchForm(new GpuPenroseSketch()));
    }
}