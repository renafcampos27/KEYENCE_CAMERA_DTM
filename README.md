# KEYENCE CAMERA DTM

Aplicação Windows Forms VB.NET (`FirstStepAppV2`) para integração de leitor KEYENCE SR-X300W (DTM) com uma página web via teclado.

## Estrutura

- `FirstStepApp.sln` — solução do Visual Studio
- `FirstStepApp.vbproj` — projeto VB.NET (.NET Framework)
- `Form1.vb` — lógica da aplicação e controlo do trigger
- `KeyenceWorker.vb` — fila serializada de comandos e ligação ao SDK
- `Form1.Designer.vb`, `Form1.resx` — interface Windows Forms
- `My Project/` — ficheiros de configuração e recursos
- `App.config` — configuração da aplicação

## Compilação

Abrir `FirstStepApp.sln` no Visual Studio para Windows, com a carga de trabalho de desenvolvimento .NET para desktop e o targeting pack .NET Framework 4.8. Selecionar **Release | x86**. As configurações Any CPU e x64 foram removidas para evitar incompatibilidades com o SDK.

As quatro DLLs (Communication, Keyence.AutoID.SDK, VncClientControlCommon e VncClientControlCommonLib) são resolvidas pela propriedade MSBuild `KeyenceSdkDir`. Ordem de selecção:

1. Caminho explícito fornecido ao MSBuild (ou variável de ambiente `KeyenceSdkDir` definida antes de iniciar o Visual Studio).
2. Pasta `SDK/x86` na raiz do projecto, se existir.
3. Pasta de distribuição existente `bin/x86/AppToControlKeyenceReader`, apenas enquanto as DLLs aí estiverem disponíveis.

Usar sempre um conjunto coerente de DLLs do SDK x86 licenciado. Não é necessário alterar manualmente cada HintPath. Se alguma DLL estiver ausente, a compilação termina com erro explícito.

Na Developer PowerShell for Visual Studio:

```powershell
msbuild FirstStepApp.sln /t:Rebuild /p:Configuration=Release /p:Platform=x86 "/p:KeyenceSdkDir=C:\SDK\x86"
```

O caminho acima é um exemplo; substituir pela pasta real das quatro DLLs ou omitir o parâmetro para usar a ordem de selecção anterior. O executável novo fica em `bin/x86/Release`. Os binários `bin/`, `obj/` e `.vs/` não são código-fonte. As DLLs de terceiros exigem verificação de licença antes de redistribuição; obter o SDK em https://www.keyence.com/support/user/barcode/sr-x/program/.

> Estado: código em desenvolvimento; deve ser validado com o leitor real antes de utilização em produção.


## Arranque e encerramento

- A janela principal abre sem criar o componente Keyence Liveview. A pesquisa continua no worker. O Liveview abre numa janela separada, sem roubar o foco do browser, numa thread STA independente; o botão Show camera preview permite reabri-la. Não são iniciadas duas sessões de imagem em simultâneo.
- Diagnóstico de arranque: `%LOCALAPPDATA%\FirstStepApp\Startup.log` (fallback: pasta temporária do utilizador). Inclui PID, etapas e excepções. Se uma instância desta versão já estiver aberta, a segunda pede a activação da janela; sem resposta em 2 s, informa que a instância anterior pode estar bloqueada. Não termina automaticamente outros processos. A protecção original do VB também é mantida; o novo mutex é global à máquina. Encerrar executáveis antigos antes de actualizar, pois não usam o novo mutex. Uma conta sem acesso ao mutex existente não pode iniciar outra sessão.
- No fecho normal o worker tenta LOFF e libertação; a pré-visualização termina em paralelo. Prazo de espera da interface: 5 s. Se o próprio processo continuar vivo 8 s depois de um pedido de encerramento, um watchdog independente termina-o. Não é uma confirmação física de LOFF. DTMs pendentes em memória podem perder-se no encerramento.
