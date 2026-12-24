# Avisar de una vulnerabilidad

[English](SECURITY_EN.md)

**No abras un issue público.** Usa el aviso privado de GitHub: [«Report a vulnerability»](https://github.com/jcarrillo-dev/native_ssh/security/advisories/new), en la pestaña *Security and quality* del repositorio. Solo lo ven quien avisa y quien mantiene el proyecto, hasta que se publique.

Cuenta, si puedes:
- la versión (`NativeSsh --version`), el paquete (Linux o Windows; normal, `-v3` o `-v4`) y el sistema donde corre;
- la distribución del servidor y sus versiones de OpenSSH y de bash;
- los pasos para reproducirlo, qué esperabas y qué pasó.

No incluyas contraseñas, claves ni tokens, ni nombres o direcciones de tus servidores.

## Qué versiones reciben arreglos

Solo la última publicada: un arreglo de seguridad sale en una versión nueva y no se lleva a las anteriores. Lo mantiene una sola persona, así que no hay un plazo de respuesta garantizado.

## Qué es una vulnerabilidad aquí

Que native_ssh no cumpla algo de lo que promete ([«Qué promete native_ssh y qué no»](docs/seguridad.md#qué-promete-native_ssh-y-qué-no) y, para el modo HTTP, [HTTP](docs/http.md)). Por ejemplo:
- una escritura que llega a un destino de solo lectura;
- una conexión a un servidor que no está en el `known_hosts`, o con una clave distinta de la guardada;
- un secreto enviado con `secreto=true` que sale en una respuesta o en el log fuera de los casos documentados;
- una orden o un dato que llega a otra sesión, otro usuario u otro servidor;
- el modo HTTP respondiendo sin el token.

No lo es que el modelo ejecute una orden dañina que la cuenta permite: native_ssh no filtra las órdenes, y es a propósito ([¿Por qué no…?](docs/por-que-no.md)). Los límites y los fallos ya conocidos están en [Limitaciones conocidas](docs/limitaciones.md) (los fallos, en una lista corta, en «Fallos conocidos» del [CHANGELOG](CHANGELOG.md)): si uno es más grave de lo que dice, avisa también.

Un fallo de la biblioteca SSH que esté también en el [SSH.NET original](https://github.com/sshnet/SSH.NET), mejor a ese proyecto; si solo está en el [fork que usa native_ssh](https://github.com/jcarrillo-dev/SSH.NET), aquí.
