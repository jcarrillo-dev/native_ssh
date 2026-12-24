namespace NativeSsh.Benchmarks.Infraestructura
{
    // Reloj fijado a mano, para dar a cada petición el FinTimestamp que toca (con empates, si se quiere).
    public sealed class RelojManual : TimeProvider
    {
        public long Ahora { get; set; }

        public override long GetTimestamp() => Ahora;
    }
}
