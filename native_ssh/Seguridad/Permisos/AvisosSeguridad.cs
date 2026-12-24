namespace NativeSsh.Seguridad.Permisos
{
    // Avisos de seguridad de la configuración local que no impiden trabajar (un known_hosts que otros pueden modificar; en
    // WSL2, claves en el disco de Windows) y que ssh_status muestra en 'avisosSeguridad' mientras sigan siendo ciertos. Cada
    // uno va por una clave (qué y qué archivo): se pone, se cambia o se quita cuando se vuelve a comprobar.
    public sealed class AvisosSeguridad
    {
        private readonly Lock _candado = new();
        private readonly Dictionary<string, string> _avisos = new(StringComparer.Ordinal);

        // aviso null: ya no hay nada que avisar de esa clave. true si el aviso es nuevo o cambió (quien lo pone lo escribe en
        // el log una sola vez).
        public bool Poner(string clave, string? aviso)
        {
            lock (_candado)
            {
                if (aviso is null)
                {
                    _ = _avisos.Remove(clave);
                    return false;
                }

                if (_avisos.TryGetValue(clave, out string? anterior) && anterior == aviso)
                    return false;

                _avisos[clave] = aviso;
                return true;
            }
        }

        // Los avisos vigentes, por orden de clave (null si no hay ninguno).
        public string[]? Listar()
        {
            lock (_candado)
            {
                if (_avisos.Count == 0)
                    return null;

                string[] claves = new string[_avisos.Count];
                _avisos.Keys.CopyTo(claves, 0);
                Array.Sort(claves, StringComparer.Ordinal);
                string[] avisos = new string[claves.Length];
                for (int i = 0; i < claves.Length; i++)
                    avisos[i] = _avisos[claves[i]];
                return avisos;
            }
        }
    }
}
