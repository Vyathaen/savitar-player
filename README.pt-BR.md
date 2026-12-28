# Savitar Player

[English](README.md) · [Deutsch](README.de.md) · [Español](README.es.md) ·
[Português (Brasil)](README.pt-BR.md) · [Русский](README.ru.md) · [简体中文](README.zh-CN.md)

**Um player de vídeo para Windows feito para a imagem.** Grátis, sem conta, sem telemetria, sem
tentativa de venda — todo recurso aberto para todo mundo, no Windows 10 e 11, x64.

O Savitar Player faz o que a maioria dos players deixa para um segundo programa, ao mesmo tempo e com
o filme rodando:

- **Movimento suave** — quadros gerados em tempo real, para um filme de 24 fps se mover com a clareza
  de uma taxa maior, sem aquele aspecto de novela.
- **Imagem mais nítida e limpa** — upscaling, debanding e dithering onde ajudam, na resolução do próprio
  filme em vez do meio-termo que o player escolhe por você.
- **HDR que cabe na sua tela** — brilho e nível de preto resolvidos a partir do seu monitor e
  calibrados com rampas de referência e leitura ao vivo, para os realces caírem onde devem e não onde um
  preset adivinha.
- **Áudio que cabe na sala** — equalizador por caixa, modo noturno e surround reduzido a estéreo por um
  filtro binaural medido.
- **Legendas sem procurar** — legendas automáticas sincronizadas com as palavras faladas, e tradução
  para o seu idioma quando o filme não traz nenhuma legível.
- **Assistir juntos** — uma sessão pela sua própria rede: as duas salas veem o mesmo quadro e ouvem o
  mesmo instante.
- **Exportar** — clipes e imagens escritos direto do player, acelerados por hardware quando a sua GPU
  oferece.

E ele diz a verdade sobre o que está fazendo: um contador de quadros perdidos ao vivo com uma sugestão
concreta quando a imagem sofre, um relato de bug que leva seu build e seu log com os nomes de arquivo
já removidos, e nenhuma análise.

![Savitar Player reproduzindo um filme com a barra lateral aberta](https://savitar-player.pages.dev/assets/player-main.jpg)

![Modo de corte no Savitar Player](https://savitar-player.pages.dev/assets/player-trim.jpg)

## Baixar

Este repositório é a página de download do player, não o código-fonte: ele carrega as versões e as
notas, e o código do player não é publicado aqui.

Pegue o instalador ou o zip portátil na **[última versão](../../releases/latest)**. Os dois aparecem
com o tamanho, e o SHA-256 deles está em `SHA256SUMS.txt` nessa mesma versão, então você confere
exatamente o que baixou (`sha256sum -c SHA256SUMS.txt`). Os mesmos arquivos, as notas de cada beta e
uma galeria de imagens estão no site, **<https://savitar-player.pages.dev>**.

[**Discord**](https://discord.gg/g5HzuXYPAs) para ajuda, avisos de versão e conversa de cinema ·
[**Ko-fi**](https://ko-fi.com/savitarmedia) se quiser deixar uma gorjeta, que não compra nada mas é
bem-vinda.

- **Instalador** — não pede senha de administrador, instala para o usuário atual e oferece
  *Install for all users* se você preferir Program Files.
- **Zip portátil** — descompacte em qualquer lugar e rode `SavitarPlayer.exe`. Nada para instalar.

O download ainda não é assinado, então o Windows SmartScreen vai avisar na primeira vez. Compare o hash
com o publicado e você sabe exatamente o que tem.

## Verifique o seu download

O download ainda não tem assinatura de certificado, então o Windows SmartScreen avisa na primeira vez
que você executa. Confira o arquivo você mesmo antes:

1. Baixe o `SHA256SUMS.txt` da mesma versão do arquivo.
2. No PowerShell, execute `Get-FileHash .\SavitarPlayer-<version>-setup.exe -Algorithm SHA256` (para
   o zip, use o nome do zip) e compare o resultado com a linha correspondente no `SHA256SUMS.txt`.
3. Se quiser uma segunda opinião, envie o arquivo para o [VirusTotal](https://www.virustotal.com/). Um
   build novo sem assinatura costuma receber de um a três avisos de scanners que sinalizam qualquer
   arquivo não assinado; o SHA-256 igual é o que prova que você tem o arquivo que publicamos.

## O que tem na pasta

O zip portátil se descompacta no mundo inteiro do player. O `SHA256SUMS.txt` dentro dele traz o
SHA-256 de cada arquivo, então qualquer arquivo pode ser conferido sozinho.

| Arquivo ou pasta | O que é |
|---|---|
| `SavitarPlayer.exe` | O player. Nada mais precisa ser aberto à mão. |
| `mpv\` | O motor de reprodução, com o próprio `mpv.com` para rodar no console e sua configuração. |
| `vapoursynth\` | O ambiente de script em que os filtros de imagem e a geração de quadros são escritos. |
| `ffmpeg\` | Usado para exportar clipes e imagens e para ler o áudio do arquivo na forma de onda. |
| `asr\` | O reconhecedor de fala das legendas automáticas. |
| `translate\` | O processo de tradução quando o filme não tem legendas legíveis. |
| `licenses\`, `NOTICE.txt`, `LICENSE.txt` | Cada componente incluído com sua licença e origem, e os termos do player. |
| `packages\` | Criada quando o player baixa um pacote de computação, modelo de fala ou de tradução. Não existe antes disso e nunca faz parte do zip. |
| `SHA256SUMS.txt` | O SHA-256 de cada arquivo do pacote. |
| `frame-generation.vpy` | Escrito ao lado do mpv enquanto uma imagem gerada roda, e removido depois. Não é distribuído. |

Configurações, log e pacotes baixados ficam em `%LOCALAPPDATA%\SavitarPlayer\` para qualquer cópia, de
modo que o zip portátil e uma instalação compartilham as mesmas preferências.

## O que o seu PC precisa

- Windows 11, ou Windows 10 64 bits a partir da versão 1607. Só x64.
- Uma GPU com suporte a DirectX 11 e driver atualizado.
- 8 GB de RAM.
- Cerca de 700 MB de espaço livre.

Nada mais é necessário: o runtime do .NET e o do Visual C++ que ele usa viajam na pasta do player, então não há download do .NET nem redistribuível para instalar.

Os recursos de imagem mais pesados são opcionais e nunca se ligam sozinhos: a geração de quadros roda
em qualquer placa Vulkan 1.2, e o pacote de computação alternativo para ela é baixado de dentro do
player se você quiser. Legendas automáticas e tradução são um pacote separado, também a pedido.

## Se algo der errado

- **O Windows diz que protegeu o seu PC.** O download ainda não é assinado. Escolha *Mais informações*
  → *Executar assim mesmo*, ou use o zip portátil. Comparar o hash com `SHA256SUMS.txt` informa mais do
  que o aviso.
- **O instalador recusa `C:\Program Files`.** Essa pasta exige a instalação para todos os usuários.
  Volte à página de conta e escolha *Install for all users*; o Windows pede permissão uma vez e o
  player vai para `C:\Program Files\SavitarPlayer`.
- **Um pacote foi para `%LOCALAPPDATA%\SavitarPlayer\packages\compute-pack` em vez da pasta do player.**
  Está certo e não é engano: uma instalação em Program Files é somente leitura para um usuário comum,
  então o player guarda os pacotes onde pode escrever. O cartão Quality mostra a pasta que encontrou.
- **Um filme abre mas nada toca.** Abra Preferências → ABOUT e pressione *Report a bug*: ele anexa o
  build, o log e o `diagnostics.txt`, com os seus nomes de arquivo já removidos. Os mesmos arquivos
  estão em `%LOCALAPPDATA%\SavitarPlayer\` (`app.log`, `diagnostics.txt`, `dumps\` se o mpv caiu).
- **Uma segunda cópia do player.** Duas janelas podem abrir filmes diferentes ao mesmo tempo; o ajuste
  fica em Preferências → PLAYBACK → *Open multiple instances*.
- **Smooth motion não faz nada.** A geração de quadros precisa de uma placa Vulkan 1.2; o contador
  abaixo da imagem diz o que a máquina está fazendo e o cartão Quality diz se há gerador ativo.
- **Rodar de dentro do zip.** Descompacte primeiro: um player aberto de dentro do arquivo não consegue
  gravar ao lado de si mesmo.
- **Começar de novo.** Preferências → RESET → *Reset to defaults & clear data* restaura uma instalação nova e remove logs, caches e pacotes baixados; *Delete compute pack* remove só o pacote de computação. Apagar `%LOCALAPPDATA%\SavitarPlayer\` faz o mesmo à mão; o programa instalado continua intacto até você desinstalar.

## Suporte

- **Relatos de bug:** [o repositório de relatos](../../../savitar-player-reports/issues)
- **As Issues deste repositório estão fechadas.** Ele só carrega versões; use o repositório de relatos acima ou o botão do player.
- **O botão Report a bug do próprio player** anexa o build e o log, com os seus nomes de arquivo já
  removidos, e nada sobre você sai da máquina.

## Licença

Uso livre de todo recurso; nada é vendido. Os termos completos — `LICENSE.txt`, versão 5 — vão ao lado
de `SavitarPlayer.exe` e são legíveis em Preferências → ABOUT.
