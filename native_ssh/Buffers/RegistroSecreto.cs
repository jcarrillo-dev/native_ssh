namespace NativeSsh.Buffers
{
    // Una copia registrada por BufferSalida.RegistrarSecreto (opaca: solo sirve para quitarla con QuitarSecreto).
    public sealed class RegistroSecreto
    {
        internal RegistroSecreto(byte[] copia) => Copia = copia;

        internal byte[] Copia { get; }
    }
}
