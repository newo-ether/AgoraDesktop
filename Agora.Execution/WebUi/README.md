# Browser assets

The files under `Assets/` are the packaged WebUI from [Agora](https://github.com/newo-ether/Agora/tree/17abae94c060d2243e30fb94f941b673d2c31d12/app/src/main/assets/webui), distributed with its [GPL v3 license](Assets/LICENSE). Third-party licenses are retained in `Assets/vendor/`. The application fonts are shared with the desktop shell.

The desktop service uses the same authenticated browser protocol and the existing desktop conversation runtime. It starts only from a local settings action. Password hashes, session digests and HTTPS identity are local to the installation and excluded from portable archives.
