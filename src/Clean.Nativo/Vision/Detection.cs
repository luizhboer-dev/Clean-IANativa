namespace Clean.Desktop.Vision;

// Caixa detectada, em pixels da TELA (já mapeada da região de captura).
internal readonly record struct Detection(float X, float Y, float Width, float Height, float Score)
{
    public float CenterX => X + Width / 2f;
    public float CenterY => Y + Height / 2f;
}
