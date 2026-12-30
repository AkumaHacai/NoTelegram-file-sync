# Observe WPF live regions from a different process, before any user action.
using namespace System.Windows.Automation
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
if (!('NoTFSProbe.Announcements' -as [type])) {
    Add-Type -ReferencedAssemblies @([AutomationElement].Assembly.Location, [AutomationElementIdentifiers].Assembly.Location, 'System.Threading.dll') -TypeDefinition @'
using System;
using System.Windows.Automation;
namespace NoTFSProbe {
    public sealed class Announcements : IDisposable {
        private AutomationElement window;
        private AutomationEventHandler handler;
        private static readonly AutomationEvent Live = AutomationElementIdentifiers.LiveRegionChangedEvent;
        private readonly object gate = new object();
        private string captured = "";
        public Announcements(AutomationElement owner) {
            window = owner;
            handler = OnEvent;
            Automation.AddAutomationEventHandler(Live, window, TreeScope.Subtree, handler);
        }
        private void OnEvent(object sender, AutomationEventArgs args) {
            try {
                var source = (AutomationElement)sender;
                if(source.Current.AutomationId == "Heading") {
                    lock(gate) captured += "[" + source.Current.Name + "]";
                }
            } catch (ElementNotAvailableException) { }
        }
        public string Read() { lock(gate) return captured; }
        public void Dispose() { Automation.RemoveAutomationEventHandler(Live, window, handler); }
    }
}
'@
}
