using System.Windows.Media;

namespace DumbTrader.Charts;

internal sealed partial class ChartSurface
{
    private static readonly ChartPalette LightPalette = new(false);
    private static readonly ChartPalette DarkPalette = new(true);
    private ChartPalette _palette = LightPalette;

    internal Brush Ink => _palette.Ink;
    internal Brush Muted => _palette.Muted;
    internal Brush SurfaceBrush => _palette.Surface;

    internal void UpdateAppearance(bool dark)
    {
        _palette = dark ? DarkPalette : LightPalette;
        RefreshFilter();
    }

    private sealed class ChartPalette
    {
        internal Brush Ink { get; }
        internal Brush Muted { get; }
        internal Brush Rise { get; }
        internal Brush Fall { get; }
        internal Brush RiseVolume { get; }
        internal Brush FallVolume { get; }
        internal Brush FlatVolume { get; }
        internal Brush Ema { get; }
        internal Brush Sma50 { get; }
        internal Brush Sma200 { get; }
        internal Brush Relative { get; }
        internal Brush Macd { get; }
        internal Brush Signal { get; }
        internal Brush Guide { get; }
        internal Brush Buy { get; }
        internal Brush Sell { get; }
        internal Brush LegendBackground { get; }
        internal Brush Surface { get; }
        internal Pen GridLine { get; }
        internal Pen Boundary { get; }
        internal Pen ZeroLine { get; }
        internal Pen CursorLine { get; }
        internal Pen GuideLine { get; }
        internal Pen ShortGuideLine { get; }
        internal Pen ExitGuideLine { get; }
        internal Pen RiseLine { get; }
        internal Pen FallLine { get; }
        internal Pen FlatLine { get; }
        internal Pen EmaLine { get; }
        internal Pen Sma50Line { get; }
        internal Pen Sma200Line { get; }
        internal Pen RelativeLine { get; }
        internal Pen MacdLine { get; }
        internal Pen SignalLine { get; }

        internal ChartPalette(bool dark)
        {
            Brush Pick(byte lr, byte lg, byte lb, byte dr, byte dg, byte db) =>
                dark ? ColorBrush(dr, dg, db) : ColorBrush(lr, lg, lb);

            Ink = Pick(28, 42, 62, 226, 236, 249);
            Muted = Pick(84, 100, 120, 166, 189, 215);
            Rise = Pick(201, 44, 52, 249, 123, 139);
            Fall = Pick(38, 92, 189, 115, 169, 249);
            RiseVolume = dark ? ColorBrush(249, 123, 139, 105) : ColorBrush(201, 44, 52, 75);
            FallVolume = dark ? ColorBrush(115, 169, 249, 105) : ColorBrush(38, 92, 189, 75);
            FlatVolume = dark ? ColorBrush(166, 189, 215, 90) : ColorBrush(84, 100, 120, 75);
            Ema = Pick(160, 94, 13, 249, 188, 100);
            Sma50 = Pick(37, 127, 95, 104, 215, 160);
            Sma200 = Pick(122, 71, 163, 191, 160, 255);
            Relative = Pick(17, 115, 128, 102, 219, 220);
            Macd = Pick(59, 87, 166, 141, 177, 253);
            Signal = Pick(166, 88, 20, 255, 164, 104);
            Guide = Pick(37, 99, 63, 110, 216, 156);
            Buy = Pick(13, 106, 73, 97, 229, 156);
            Sell = Pick(143, 33, 104, 251, 130, 201);
            LegendBackground = Pick(244, 247, 251, 27, 42, 61);
            Surface = Pick(255, 255, 255, 16, 28, 46);
            GridLine = MakePen(Pick(228, 234, 242, 45, 61, 81));
            Boundary = MakePen(Pick(199, 210, 224, 70, 89, 112));
            ZeroLine = MakePen(Pick(137, 152, 174, 128, 150, 177), 1, DashStyles.Dash);
            CursorLine = MakePen(Pick(72, 92, 119, 156, 182, 214), 1, DashStyles.Dash);
            GuideLine = MakePen(Guide, 1, DashStyles.Dash);
            ShortGuideLine = MakePen(Sell, 1, DashStyles.Dash);
            ExitGuideLine = MakePen(Signal, 1, DashStyles.Dash);
            RiseLine = MakePen(Rise);
            FallLine = MakePen(Fall);
            FlatLine = MakePen(Muted);
            EmaLine = MakePen(Ema, 1.35);
            Sma50Line = MakePen(Sma50, 1.35);
            Sma200Line = MakePen(Sma200, 1.35);
            RelativeLine = MakePen(Relative, 1.65);
            MacdLine = MakePen(Macd, 1.45);
            SignalLine = MakePen(Signal, 1.35);
        }
    }
}
