// Listen from the test process. Checking Heading.Text alone cannot prove
// that assistive technology was notified before focus moved to a button.
using System;
using System.Windows.Automation;

namespace NoTFSFixture
{
    public sealed class LiveHeading : IDisposable
    {
        private readonly AutomationElement wizard;
        private readonly AutomationEventHandler handler;
        private static readonly AutomationEvent Live = AutomationElementIdentifiers.LiveRegionChangedEvent;
        private volatile string last;

        public LiveHeading(AutomationElement window)
        {
            wizard = window;
            handler = OnEvent;
            Automation.AddAutomationEventHandler(Live, wizard, TreeScope.Subtree, handler);
        }

        public string Last { get { return last; } }

        private void OnEvent(object sender, AutomationEventArgs args)
        {
            try
            {
                var current = ((AutomationElement)sender).Current;
                if (current.AutomationId == "Heading") last = current.Name;
            }
            catch (ElementNotAvailableException) { }
        }

        public void Dispose()
        {
            Automation.RemoveAutomationEventHandler(Live, wizard, handler);
        }
    }
}
