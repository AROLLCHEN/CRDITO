using System;

namespace CSharpPlugin
{
    // Only a starting point for ChooseLocationInteractively, never a final click.
    internal sealed class CompactPickup
    {
        private readonly string _job;
        private readonly string _sheet;
        private readonly IntPtr _canvas;
        public int X { get; private set; }
        public int Y { get; private set; }

        public CompactPickup(string job, string sheet, IntPtr canvas, int x, int y)
        {
            _job = job;
            _sheet = sheet;
            _canvas = canvas;
            Update(x, y);
        }

        public void Update(int x, int y)
        {
            X = x;
            Y = y;
        }

        public bool Matches(string job, string sheet, IntPtr canvas) =>
            job == _job && canvas != IntPtr.Zero && canvas == _canvas &&
            !string.IsNullOrWhiteSpace(_sheet) && string.Equals(_sheet, sheet, StringComparison.OrdinalIgnoreCase);
    }
}
