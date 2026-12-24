using NativeSsh.Buffers;

namespace NativeSsh.Test.Utilidades
{
    // Ganchos de una sola vez para las consultas de un almacén de secretos (SecretosSesion.ConsultaPrueba). Los almacenes
    // abiertos son de todo el proceso, y la cola de una sesión, que corre sin el ámbito de su prueba, busca en todos al componer
    // un texto: al gancho de «buscar» de una prueba lo puede llamar cualquier otra que corra a la vez.
    internal static class GanchoSecretos
    {
        // Hace 'accion' la primera vez que la prueba que lo pone (su ámbito) entra en la consulta 'nombre'. Si contaba también la
        // cola de otra, la acción (liberar los secretos) caía en mitad de su búsqueda, que ya no podía leer el almacén, y el
        // texto de esa otra prueba salía entero como la marca.
        internal static Action<string> Una(string nombre, Action accion)
        {
            object? ambito = SecretosVivos.CapturarAmbitoPrueba();
            Action<string> una = UnaDeCualquiera(nombre, accion);
            return consulta =>
            {
                if (ReferenceEquals(SecretosVivos.CapturarAmbitoPrueba(), ambito))
                    una(consulta);
            };
        }

        // Lo mismo, entre quien entre: para una consulta que hace la cola de la propia sesión, que no lleva el ámbito de su
        // prueba. Solo vale para «maxbytes», que cada sesión le hace a su almacén y a ningún otro.
        internal static Action<string> UnaDeCualquiera(string nombre, Action accion)
        {
            bool isHecho = false;
            return consulta =>
            {
                if (isHecho || consulta != nombre)
                    return;
                isHecho = true;
                accion();
            };
        }
    }
}
