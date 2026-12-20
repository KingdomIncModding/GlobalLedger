using System;
using System.Runtime.CompilerServices;

namespace KingdomGlobalLedger.Verification
{
    internal sealed class ActivityScopeFixture
    {
        internal Action<float> Body;
        internal int Calls;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Update(float delta) { Calls++; Body?.Invoke(delta); }
    }
}
