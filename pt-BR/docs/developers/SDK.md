# SDK (NexKeyRuntime)

[English](../../../docs/developers/SDK.md) · [Português](SDK.md)

[Início](../../README.md) · [Guia do Desenvolvedor](../DEVELOPERS.md) · [SDK](SDK.md) · [Licenças](LICENSING.md) · [Commerce](COMMERCE.md) · [Releases](RELEASES.md) · [DCTL](DCTL.md) · [MIDI](MIDI.md)

## 1. Visão Geral e OpenKey

A `NexKeyRuntime` (`ABI 1.0`, série `1.x`) é uma biblioteca nativa em C/C++ conectada ao OpenKey para verificação offline de licenças, ativação autônoma, consulta de releases, avisos de produto e controle físico MIDI. Headers públicos, JSON Schemas, exemplos e binários pré-compilados estão publicados em [ciqueira/NexKeyRuntime](https://github.com/ciqueira/NexKeyRuntime).

- **`NexKeyRuntimeLicenseHandle`:** verificação offline de certificados Ed25519, binding de hardware, refresh em background, envelopes air-gap e Render-Safe Archival.
- **`NexKeyRuntimeHandle`:** consulta não bloqueante de updates e avisos em texto puro localizados.
- **Transporte embutido:** usa a stack HTTPS nativa do sistema operacional (sem depender de `libcurl` ou OpenSSL).
- **`ProductData` assinado:** após o onboarding do tenant, o Nexus emite `tenant_id`, keyring de assinatura e o blob público assinado `ProductData` (keyring público + URL do gateway, sem chave privada; seguro para repositórios públicos).

A SDK suporta dois modos de integração na mesma ABI C: **Modo Plugin** (`#2-modo-plugin`) e **Modo Standalone** (`#3-modo-standalone`).

## 2. Modo Plugin

Use o Modo Plugin ao distribuir um plugin OFX ou pacote DCTL acompanhado do aplicativo desktop MCNexus. O MCNexus ativa, baixa, atualiza e faz rollback em segundo plano; o plugin apenas verifica o recibo local em disco.

```c
#include <nexkeyruntime/nexkeyruntime.h>

NexKeyRuntimeLicenseHandle *license = nexkeyruntime_license_create();
nexkeyruntime_license_set_product_data(license, PRODUCT_DATA);
nexkeyruntime_license_set_tenant_id(license, "seu-tenant-id");
nexkeyruntime_license_set_variant(license, "download:default");
nexkeyruntime_license_load_local(license);

/* Caminho crítico: leitura atômica única, sem lock, sem I/O e sem rede. */
if (nexkeyruntime_license_render_decision(license) == NEXKEYRUNTIME_RENDER_ALLOW) {
    render_frame(frame);
}

/* Ler edição (Demo/Trial/Full) fora da thread de render. */
NexKeyRuntimeLicenseSnapshot snapshot = { sizeof(snapshot) };
if (nexkeyruntime_license_get_snapshot(license, &snapshot) == NEXKEYRUNTIME_OK) {
    set_watermark_enabled(snapshot.edition_enum == NEXKEYRUNTIME_EDITION_DEMO);
}
```

## 3. Modo Standalone

Use o Modo Standalone ao integrar a `NexKeyRuntime` em aplicativos desktop nativos, ferramentas CLI, nodes de render farm headless ou distribuidores próprios sem o aplicativo desktop MCNexus no fluxo.

### Divisão de responsabilidades

| Camada | Entregue pela SDK NexKeyRuntime + Backend Nexus | Sob responsabilidade do integrador |
|---|---|---|
| **Núcleo de licenças** | ABI C estável (`1.0`), verificação Ed25519 local, binding de hardware, escopos `USER`/`SYSTEM` | Chamadas da API C no ciclo de vida da aplicação |
| **Transporte de rede** | Stack HTTPS nativa do sistema operacional (sem depender de `libcurl` ou OpenSSL) | Execução de chamadas bloqueantes em thread de UI ou worker |
| **Ciclo de vida e automação** | Refresh em background, callback de status, detecção headless/render farm, envelopes JSON air-gap | Interface de ativação, status e erro (GUI ou CLI) |
| **Commerce e portal** | Checkout Stripe direto (0% de comissão), upgrade `Demo`/`Trial` para `Full` na mesma chave, Account Portal (`account.mcnexus.app`) | Página de preços, canal de suporte e termos do produto |
| **Releases e avisos** | Polling cacheado de metadata via `NexKeyRuntimeHandle` | Instalador, empacotamento, download/update e UI de avisos |
| **Continuidade e CLI** | Keyring Ed25519 de 4 slots, chave de recuperação offline, CLI `nexkeyctl` | Guarda offline da chave privada de recuperação |

### Ciclo autônomo da API C

Chamadas de rede bloqueantes (`_activate`, `_deactivate`, `_request_sync`) devem rodar em thread de UI ou worker, nunca em callback de render em tempo real.

```c
#include <nexkeyruntime/nexkeyruntime.h>

static void on_license_status(NexKeyRuntimeLicenseStatus status, void *user_data) {
    /* Executa em thread de background da SDK. Não bloqueie nem chame o handle aqui. */
    (void)user_data;
    record_status_change(status);
}

NexKeyRuntimeLicenseHandle *license = nexkeyruntime_license_create();
nexkeyruntime_license_set_product_data(license, PRODUCT_DATA);
nexkeyruntime_license_set_tenant_id(license, "seu-tenant-id");
nexkeyruntime_license_set_variant(license, "download:default");
nexkeyruntime_license_set_scope(license, NEXKEYRUNTIME_SCOPE_USER);
nexkeyruntime_license_set_metadata(license, "product", "MeuAppStandalone");
nexkeyruntime_license_set_metadata(license, "appVersion", "1.0.0");
nexkeyruntime_license_set_callback(license, on_license_status, NULL);

nexkeyruntime_license_load_local(license);
nexkeyruntime_license_set_license_key(license, user_entered_key);
nexkeyruntime_license_activate(license);

/* Sincronização opcional ou devolução de vaga em autoatendimento. */
nexkeyruntime_license_request_sync(license, 0);
nexkeyruntime_license_deactivate(license);

nexkeyruntime_license_destroy(license);
```

A desativação em autoatendimento (`nexkeyruntime_license_deactivate()`) aplica limite padrão de 5 desativações por licença a cada 30 dias. Em caso de erro de política ou servidor, o recibo local é preservado.

### Escopo de armazenamento (`USER` vs. `SYSTEM`) e threading

- Chame `nexkeyruntime_license_set_scope()` antes de `load_local()` ou `activate()`:
  - `NEXKEYRUNTIME_SCOPE_USER` (padrão): grava o recibo no diretório do perfil do usuário atual.
  - `NEXKEYRUNTIME_SCOPE_SYSTEM`: grava o recibo em local compartilhado da máquina para serviços, estações multiusuário e render farms.
- O `NexKeyRuntimeLicenseHandle` deduplica o refresh em background entre múltiplas instâncias no mesmo processo e cede prioridade durante render ativo. O `NexKeyRuntimeHandle` (updates/avisos) não deduplica: mantenha um singleton por processo.
- `nexkeyruntime_license_destroy()` e `nexkeyruntime_destroy()` interrompem e aguardam suas threads internas antes de retornar.

### Processos headless, CLI e envelopes air-gap

- **Override headless:** chame `nexkeyruntime_license_set_headless(handle, 1)` em nodes de render ou workers CLI para operar apenas offline e evitar rajadas de sincronização em render farms. Passe `0` para forçar sincronização interativa quando a detecção automática divergir do esperado.
- **Fluxo air-gap (envelopes JSON assinados, `.req` / `.resp`):**
  1. Exporte a requisição com `nexkeyruntime_license_export_activation_request(handle, path)` (binding derivado da máquina, tenant, entitlement e prefixo opcional da chave; sem segredos nem IDs brutos de hardware; chave opcional na exportação).
  2. Assine a requisição pelo Account Portal, gateway ou chave de recuperação offline do desenvolvedor.
  3. Importe o certificado com `nexkeyruntime_license_publish_receipt(handle, cert_text)`.
  4. Libere a vaga offline com `nexkeyruntime_license_export_deactivation_proof(handle, path)`. Os recibos locais são apagados **antes** da gravação da prova; a operação é irreversível localmente.
- **Utilitário CLI:** `nexkeyctl` expõe os mesmos fluxos de ativação, desativação, status e offline direto pelo terminal.

### Commerce e Account Portal

O checkout Stripe direto (0% de comissão da plataforma) suporta compras únicas, assinaturas recorrentes e licenças multi-seat por quantidade, com upgrade automático de `Demo`/`Trial` para `Full` na mesma chave. Veja [Commerce e Fulfillment](COMMERCE.md). Usuários finais em qualquer plano (incluindo Comunidade e Comercial Start) podem acessar [account.mcnexus.app](https://account.mcnexus.app) para consultar licenças e pedidos e liberar vagas de máquinas inacessíveis; respostas air-gap estão disponíveis nos planos Comercial Pro e Comercial SDK.

## 4. Updates e Avisos via SDK

Tanto o Modo Plugin quanto o Modo Standalone podem consultar releases e avisos via `NexKeyRuntimeHandle` (`nexkeyruntime_create()`, `nexkeyruntime_request_check()`, `nexkeyruntime_get_snapshot()`, `nexkeyruntime_get_active_notice()`).

- **Restrição de URLs:** as ações nativas (`open_update_action` / `open_notice_action`) exigem que `deepLink` comece com `mcnexus://updates/` ou `mcnexus://notices/` e que `notesURL` / `fallbackURL` comecem com `https://mcnexus.app/`. Apps standalone com instalador ou páginas de download próprias devem ler `latest_version`, `release_id`, `notice.title` e `notice.message` do snapshot e abrir suas próprias URLs (ou fornecer um callback `fetch_manifest`).

## 5. Plataformas, Build e Licença Binária

- **Disponível hoje:** macOS Universal (`arm64` + `x86_64`) e Windows (`x64`, `x86`, `arm64`). Linux e bindings FFI (Rust, Swift, Python, .NET) estão no [roadmap](../ROADMAP.md).
- **CRT estático no Windows:** `nexkeyruntime.lib` é compilada com `/MT` (`MultiThreaded`). Linkar com `/MD` (padrão do CMake) falha com `LNK2038`. Defina antes de declarar o target:

```cmake
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
```

- **Licença binária (`BINARY_LICENSE.md`):** linkar os binários compilados da SDK é gratuito no plano **Comunidade** quando o produto for gratuito para o usuário final (incluindo apps standalone). Um plano comercial ativo (`Start`, `Pro` ou `SDK`) é exigido ao cobrar do usuário final. Produtos que linkam o binário devem exibir atribuição visível ao `NexKeyRuntime` (nome e link para `https://github.com/ciqueira/NexKeyRuntime`) na tela Sobre/Créditos ou na documentação. Veja [BINARY_LICENSE.md](https://github.com/ciqueira/NexKeyRuntime/blob/main/BINARY_LICENSE.md).

## 6. Validação Local no Sandbox

Valide o Modo Plugin, o Modo Standalone, envelopes air-gap e modo headless sem instalar o DaVinci Resolve nem o aplicativo desktop MCNexus:

- **Sandbox:** [NexKeyRuntime/sandbox](https://github.com/ciqueira/NexKeyRuntime/tree/main/sandbox)
- **Exemplos:** [01-minimal](https://github.com/ciqueira/NexKeyRuntime/tree/main/examples/01-minimal) · [02-activation](https://github.com/ciqueira/NexKeyRuntime/tree/main/examples/02-activation) · [05-offline](https://github.com/ciqueira/NexKeyRuntime/tree/main/examples/05-offline)

```bash
./build/bin/nexkeyctl --status --tenant=mcnexus-sandbox --product-file=sandbox/mcnexus-sandbox.nexkeydat
./build/bin/nexkeyctl --activate --key=2D3CD5-45AEE1-B61D54-86DB2C-7307CD-A7664D08 --tenant=mcnexus-sandbox --product-file=sandbox/mcnexus-sandbox.nexkeydat
```

Para provisionamento do tenant e emissão do `ProductData`, envie o formulário do [Guia do Desenvolvedor](../DEVELOPERS.md) para [hello@mcnexus.app](mailto:hello@mcnexus.app).
