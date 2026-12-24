using NativeSsh.Transporte;

namespace NativeSsh.Seguridad
{
    // Variables de entorno cuyo valor es un secreto de native_ssh (no las de rutas a ficheros). Lista única: se quitan del
    // entorno de 'ssh -G' (un Match exec las vería) y ${VAR} en un IdentityFile no las expande (su valor acabaría en los
    // errores, en los mensajes de credenciales y en el log). Toda variable secreta nueva se añade aquí.
    public static class VariablesSecretas
    {
        public const string Contrasena = "NATIVE_SSH_PASSWORD";
        public const string Passphrase = "NATIVE_SSH_PASSPHRASE";

        public static readonly string[] Nombres = [Contrasena, Passphrase, TokenHttp.VariableToken];

        public static bool IsSecreta(string nombre)
        {
            foreach (string candidata in Nombres)
                if (string.Equals(candidata, nombre, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        // Quita del entorno de un hijo toda variable que IsSecreta reconoce, con cualquier combinación de mayúsculas. Antes se
        // quitaba solo el nombre exacto (Remove distingue mayúsculas en Linux, donde el entorno las distingue), y
        // 'native_ssh_password' llegaba a 'ssh -G' y a un Match exec aunque IsSecreta la tratara como secreta.
        public static void QuitarDe(IDictionary<string, string?> entorno)
        {
            List<string> secretas = [];
            foreach (string nombre in entorno.Keys)
                if (IsSecreta(nombre))
                    secretas.Add(nombre);
            foreach (string nombre in secretas)
                _ = entorno.Remove(nombre);
        }
    }
}
