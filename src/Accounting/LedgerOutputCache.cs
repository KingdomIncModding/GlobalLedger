using KingdomFoundation.Api;
using System.Collections.Generic;

namespace KingdomGlobalLedger
{
    // Inventory membership is unchanged on most updates. Keep the exact reference set until a port changes.
    internal sealed class LedgerOutputCache
    {
        internal readonly HashSet<GameInventoryItem> Items = new HashSet<GameInventoryItem>();
        readonly List<WorkspacePort> ports = new List<WorkspacePort>();
        readonly List<long> revisions = new List<long>();
        bool captured;
        internal int Captures { get; private set; }

        internal bool Changed(WorkspaceObject element)
        {
            var outputs = element.Outputs;
            if (!captured || ports.Count != outputs.Count) return true;
            for (int i = 0; i < outputs.Count; i++)
            {
                var port = outputs[i];
                if (!ReferenceEquals(ports[i], port) || revisions[i] != port.BufferRevision) return true;
            }
            return false;
        }

        internal HashSet<GameInventoryItem> Read(WorkspaceObject element)
        {
            if (!Changed(element)) return Items;
            Items.Clear();
            ports.Clear();
            revisions.Clear();
            var outputs = element.Outputs;
            for (int i = 0; i < outputs.Count; i++)
            {
                var port = outputs[i];
                ports.Add(port);
                revisions.Add(port.BufferRevision);
                var buffer = port.BufferedItems;
                for (int j = 0; j < buffer.Count; j++)
                    if (buffer[j] != null) Items.Add(buffer[j]);
            }
            captured = true;
            Captures++;
            return Items;
        }
    }
}
