namespace NativeSsh.Test.Sesion.Falsos
{
    // Lo que contesta a un script de escritura de native_ssh un servidor que la hace: 0 y la fase que confirma que el contenido quedó
    // puesto (sin ella, un 0 es un error). null si el comando no es uno de esos scripts.
    internal static class EscrituraFalsa
    {
        private const string Marca = "\nmarca=";

        public static RespuestaFalsa? Hecha(string comando) => comando.IndexOf(Marca, StringComparison.Ordinal) is >= 0 and var inicio
            ? new($"__NS_W_{comando.Substring(inicio + Marca.Length, 32)}__ fase {(comando.Contains("anunciar fase anexando", StringComparison.Ordinal) ? "anexado" : "colocado")}\n")
            : null;
    }
}
