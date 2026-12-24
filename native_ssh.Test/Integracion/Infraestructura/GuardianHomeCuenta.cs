using System.Text;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // El home de la cuenta de pruebas: en él solo puede aparecer lo que creen las pruebas, y se limpia. Al crear el sshd
    // local con la cuenta toma, por una sesión de la cuenta, los nombres del primer nivel de su home y el sha256 de cada
    // archivo; al pararlo borra lo nuevo (lo crearon las pruebas: nadie más usa la cuenta) y falla si algo de lo que ya había
    // desapareció o cambió (su perfil, sus claves, su historial: ninguna prueba debe tocarlos).
    internal sealed class GuardianHomeCuenta
    {
        // Una línea por entrada: el sha256 de un archivo regular ('-' si no lo es), un tabulador y el nombre.
        private const string Listado = "cd -P ~ || exit 1; for n in .[!.]* ..?* *; do [ -e \"$n\" ] || [ -L \"$n\" ] || continue; if [ -f \"$n\" ] && [ ! -L \"$n\" ]; then h=$(sha256sum < \"$n\" | cut -c1-64); else h=-; fi; printf '%s\\t%s\\n' \"$h\" \"$n\"; done";

        private readonly CuentaPruebas _cuenta;
        private readonly string _home;
        private readonly Dictionary<string, string> _inicial;

        internal GuardianHomeCuenta(CuentaPruebas cuenta, string home)
        {
            _cuenta = cuenta;
            _home = home;
            _inicial = Leer();
        }

        internal void LimpiarYComprobar()
        {
            Dictionary<string, string> ahora = Leer();
            List<string> nuevos = [];
            List<string> problemas = [];
            foreach ((string nombre, string huella) in ahora)
                if (!_inicial.TryGetValue(nombre, out string? antes))
                    nuevos.Add(nombre);
                else if (!string.Equals(antes, huella, StringComparison.Ordinal))
                    problemas.Add($"cambió {nombre}");
            foreach (string nombre in _inicial.Keys)
                if (!ahora.ContainsKey(nombre))
                    problemas.Add($"desapareció {nombre}");

            if (nuevos.Count > 0)
            {
                // A la traza interna: lo que dejaron las pruebas en el home de la cuenta (y se borra).
                NativeSsh.Comun.DepuracionInterna.Escribir($"home de la cuenta de pruebas {_home} al parar, nuevo: {string.Join(", ", nuevos)}");
                Borrar(nuevos);
            }
            if (problemas.Count > 0)
                throw new InvalidOperationException($"El home de la cuenta de pruebas ({_cuenta.Usuario}, {_home}) cambió en lo que ya tenía: {string.Join(", ", problemas)}. Las pruebas solo pueden crear cosas nuevas en él (se borran al terminar).");
        }

        private Dictionary<string, string> Leer()
        {
            (int codigo, string salida) = _cuenta.Ssh(Listado);
            if (codigo != 0)
                throw new InvalidOperationException($"No se pudo listar el home de la cuenta de pruebas ({_cuenta.Usuario}): {salida}");
            Dictionary<string, string> entradas = new(StringComparer.Ordinal);
            foreach (string linea in salida.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                int tab = linea.IndexOf('\t', StringComparison.Ordinal);
                if (tab <= 0)
                    throw new InvalidOperationException($"Línea del listado del home de la cuenta de pruebas que no se entiende: '{linea}'.");
                entradas[linea[(tab + 1)..]] = linea[..tab];
            }

            return entradas;
        }

        // Solo nombres del primer nivel del home de la cuenta (sin '/', ni '.' ni '..'), entre comillas simples.
        private void Borrar(List<string> nombres)
        {
            StringBuilder orden = new("cd -P ~ || exit 1; rm -rf --");
            foreach (string nombre in nombres)
            {
                if (nombre.Length == 0 || nombre is "." or ".." || nombre.Contains('/', StringComparison.Ordinal))
                    throw new InvalidOperationException($"Nombre del home de la cuenta de pruebas que no se borra: '{nombre}'.");
                _ = orden.Append(" '").Append(nombre.Replace("'", "'\\''", StringComparison.Ordinal)).Append('\'');
            }

            (int codigo, string salida) = _cuenta.Ssh(orden.ToString());
            if (codigo != 0)
                throw new InvalidOperationException($"No se pudo borrar del home de la cuenta de pruebas lo que dejaron las pruebas ({string.Join(", ", nombres)}): {salida}");
        }
    }
}
