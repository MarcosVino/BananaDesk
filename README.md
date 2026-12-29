# 🍌 BananaDesk — Família BananaLab

Modulador de Voz, Soundboard instantâneo e Clonagem de Voz por IA (100% local, **R$ 0,00**) para Discord e jogos no Windows.

## Destaques
- **Ultra leve por padrão (~2 MB de instalação / 0 MB de VRAM):** o app base (Soundboard + Voicebox DSP) não pesa no PC e roda liso enquanto você joga.
- **Clonagem de Voz IA sob demanda (`💎 Ultra 44.1kHz F0` / `🏆 HD 22k` / `⚡ Rápido`):**
  - Baixada e ligada **apenas se o usuário quiser**, com detecção automática da GPU/VRAM e aviso de desempenho para proteger FPS em jogos.
  - Suporte **sem limite de duração** (arraste áudios ou lives inteiras `.mp3`/`.wav`/`.mp4`/`.mkv` — o minerador extrai os 60s mais limpos e gera super-embedding multi-segmento).
  - 16 vozes prontas (incluindo 8 vozes em Português BR estúdio) + estúdio *Clonar Frase → Soundboard*.
- **Atualizações automáticas (padrão BananaLab):** ao lançar uma nova versão no GitHub Releases, o BananaDesk detecta, verifica SHA-256, atualiza e reinicia sozinho.

## Como compilar o kit completo (`BananaDesk-Setup.exe`)
```powershell
.\scripts\build-release.ps1
```
Gera em `dist/`:
- `BananaDesk-Setup.exe` — Instalador customizado nativo (sem precisar de admin, instala .NET 9 automaticamente se faltar, cria atalhos + Desinstalar pelo Windows).
- `BananaDesk-Setup.zip` — Versão ZIP pronta para enviar no Discord.
- `BananaDesk.exe` — Binário único usado pelo auto-updater.

## Como publicar uma atualização para todos os usuários
```powershell
.\scripts\set-version.ps1 1.0.1 -Notes "v1.0.1: Descrição das novidades"
.\scripts\build-release.ps1
git add -A
git commit -m "Release v1.0.1"
git tag v1.0.1
git push origin main --tags
```
O GitHub Actions (`.github/workflows/release.yml`) compila e publica a Release automaticamente — todos os usuários recebem o aviso de atualização na hora!
