# Licenças e Ativações

[English](../../../docs/developers/LICENSING.md) · [Português](LICENSING.md)

[Início](../../README.md) · [Guia do Desenvolvedor](../DEVELOPERS.md) · [SDK](SDK.md) · [Licenças](LICENSING.md) · [Commerce](COMMERCE.md) · [Releases](RELEASES.md) · [DCTL](DCTL.md) · [MIDI](MIDI.md)

## 1. Arquitetura Plugável de Licenças

A plataforma separa a gestão de licenças da entrega de releases, updates e instalação no desktop. Um produto pode operar no circuito nativo OpenKey ou acoplar uma SDK de licenças externa ao aplicativo desktop MCNexus:

- **OpenKey (nativo):** emite chaves gratuitas e comerciais (`Beta`, `Demo`, `Trial` e `Full`), controla limites de assentos, permite desativação em autoatendimento e conecta-se diretamente ao Nexus Commerce e ao Account Portal (`account.mcnexus.app`). Para detalhes da integração em C/C++, veja [SDK (NexKeyRuntime)](SDK.md).
- **Cryptlex (em produção):** backend alternativo para produtos que já utilizam a SDK e o emissor próprios do Cryptlex. Os produtos são vendidos e emitidos pelo canal do desenvolvedor enquanto o MCNexus assume instalação nativa, updates em 1 clique e rollback.
- **Motores e SDKs externos (roadmap):** conector desacoplado que permite acoplar sistemas de licenças proprietários ou de terceiros sem trocar a biblioteca embarcada no produto.

## 2. Edições e Isolamento de Canais

O OpenKey suporta quatro edições nativas e aplica a separação de canais de release no servidor:

- **`Beta`:** restrita a testers convidados (somente canal `beta`) e bloqueada contra emissão no checkout por política.
- **`Demo`:** avaliação sem prazo de expiração; o produto lê a edição ativa no snapshot da SDK para aplicar marca d'água ou limite de função.
- **`Trial`:** funcionalidade completa com contagem regressiva iniciada na primeira ativação conforme o prazo configurado na oferta.
- **`Full`:** acesso perpétuo ou por assinatura. Licenças de produção (`Full`, `Trial`, `Demo`) recebem estritamente releases do canal `stable`.

## 3. Janela Offline e Envelopes Air-Gap (.req / .resp)

Cada certificado Ed25519 assinado carrega dois prazos independentes:

- **Janela de renovação:** quando a SDK começa a tentar atualizar o certificado em segundo plano (padrão 24 horas).
- **Limite rígido offline:** prazo máximo aplicado localmente pela SDK sem conexão (padrão 30 dias, configurável até 365 dias). O emissor garante que a janela offline cubra múltiplas tentativas de renovação.

Em estações isoladas sem internet, exporte uma requisição JSON assinada (`.req`), assine pelo Account Portal, pelo gateway ou pela chave de recuperação gerando um envelope `.resp` e importe offline. A devolução de vaga usa o mesmo fluxo por arquivo.

## 4. Render-Safe Archival

Permite reabrir, renderizar e arquivar projetos finalizados sem marca d'água e sem conexão em máquinas com licença `Demo` ativa (incluindo após o término de uma assinatura rebaixada para `Demo`). Projetos salvos com licença ativa renderizam sem marca d'água e offline sem transmitir imagens, timelines ou valores de parâmetro; máquinas sem nenhuma licença permanecem em bypass. Qualquer alteração de parâmetro ou aplicação do plugin em novos clipes exige licença ativa.

## 5. Keyring de Assinatura (4 Slots) e Chave de Recuperação

Cada keyring de tenant comporta até **4 chaves públicas Ed25519**, permitindo rotação de chave sem quebrar instalações existentes. Nos planos Comercial Pro e Comercial SDK, o desenvolvedor gera e mantém suas próprias chaves offline de assinatura e recuperação: a metade privada nunca passa pelos servidores do Nexus, permitindo emitir certificados de emergência sem depender da infraestrutura da plataforma. Veja [Continuidade e Recuperação](../CONTINUITY.md).
