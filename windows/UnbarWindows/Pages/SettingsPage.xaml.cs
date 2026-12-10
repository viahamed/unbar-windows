using System.Windows.Controls;

namespace UnbarWindows.Pages
{
    // Stub: replaced by the full-UI build (Servers / Settings / Guide /
    // About + sub-pages). The shell references this type so navigation
    // compiles; the content is filled in by the page subagent.
    public partial class SettingsPage : UserControl, IPageRefreshable
    {
        public SettingsPage()
        {
            InitializeComponent();
        }

        public void Refresh()
        {
        }

        // Opens a sub-page inside Settings (nettest / logs / history /
        // geo). Filled in by the full-UI build.
        public void ShowSubPage(string subPage)
        {
        }
    }
}
