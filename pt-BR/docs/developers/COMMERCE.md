# Commerce e Fulfillment

[English](../../../docs/developers/COMMERCE.md) · [Português](COMMERCE.md)

[Início](../../README.md) · [Guia do Desenvolvedor](../DEVELOPERS.md) · [Licenciamento](LICENSING.md) · [Commerce e Fulfillment](COMMERCE.md) · [Releases](RELEASES.md) · [DCTL](DCTL.md) · [MIDI](MIDI.md)

## 1. Visão Geral (Stripe Direto com 0% de Comissão)

O Nexus Commerce conecta o checkout diretamente à conta **Stripe** do próprio desenvolvedor com **0% de comissão da plataforma** (aplicam-se apenas as taxas padrão do Stripe na conta do vendedor; o Nexus não atua como Merchant of Record). Um catálogo de ofertas vincula preço, produto, edição, entitlements por variante, conta de pagamento e as URLs jurídicas exibidas no checkout.

- **Em produção hoje:** Stripe nativo (compra única, assinaturas recorrentes e licenciamento multi-seat por quantidade via Payment Links e webhooks verificados).
- **No roadmap:** adaptadores padronizados de webhook para Lemon Squeezy, Shopify e Pix.

## 2. Identidade do Comprador (E-mail OTP, Google, GitHub)

Compradores e usuários de plugins gratuitos não precisam de conta no GitHub para resgatar ou comprar um produto. Em produção, os portais de resgate e compra suportam:

- **Verificação por E-mail (OTP)** (código de verificação temporário com proteção anti-abuso);
- **Google OAuth**;
- **GitHub OAuth**.

## 3. Entrega Única e Proteção contra Duplicidade

Após a confirmação do pagamento, o webhook bridge registra o pedido e o evento de pagamento, rastreia cada tentativa de entrega por pedido e deduplica retentativas do Stripe para impedir emissão duplicada de chaves. A chave emitida é exibida em tela (revelação única) e enviada por e-mail transacional.

## 4. Upgrade na Mesma Chave de Demo/Trial para Full

Quando um cliente avalia um plugin com chave `Demo` ou `Trial` e depois compra a licença `Full` usando o **mesmo e-mail verificado**, o Nexus promove automaticamente a chave existente para `Full`. Na sincronização seguinte, a `NexKeyRuntime` atualiza `edition_enum` para `NEXKEYRUNTIME_EDITION_FULL` sem reinstalar arquivos e sem quebrar timelines ou projetos salvos.

## 5. Assinaturas Recorrentes (Sincronização de Ciclo no Stripe)

O Nexus sincroniza os eventos de assinatura do Stripe diretamente com a chave de licença emitida:

- **Ativa e em retentativa (`past_due`):** enquanto o Stripe tenta novamente uma cobrança que falhou, a licença permanece `Full` para não interromper trabalhos em andamento.
- **Cancelada, inadimplente ou reembolso total do ciclo:** quando a assinatura é encerrada (`canceled`, `unpaid`) ou recebe reembolso total do ciclo atual, a chave é rebaixada automaticamente para `Demo`, preservando o histórico da licença. Reembolsos parciais não rebaixam a chave.
- **Re-assinatura na mesma chave:** se o mesmo comprador voltar a assinar depois, a chave existente retorna automaticamente para `Full`, sem emitir chave duplicada nem quebrar projetos salvos.
- **Sincronização offline:** o rebaixamento entra em vigor nas estações na próxima sincronização em segundo plano ou ao término da janela offline da licença.

## 6. Limite de Ativações por Compra (Multi-Seat)

Cada oferta pode usar um limite fixo de máquinas por chave ou definir o limite de ativações diretamente pela quantidade comprada no Stripe, tanto em compra única quanto em assinatura recorrente. Por padrão, cada assento libera uma estação; a oferta também pode liberar mais de uma máquina por assento (por exemplo, 1 assento para 2 máquinas):

- **Aumento de assentos:** adicionar assentos em uma assinatura entra em vigor imediatamente na chave de licença.
- **Redução de assentos:** reduzir assentos pelo Stripe Customer Portal entra em vigor no fim do ciclo pago atual. Na virada do ciclo, o comprador tem um prazo curto de tolerância para desativar as máquinas extras manualmente; se o uso continuar acima do novo limite depois disso, as máquinas sem uso há mais tempo são liberadas automaticamente.

## 7. Aceite Legal Auditável e Divisão de Responsabilidades

Cada compra registra o carimbo de data/hora e a versão exata dos Termos, Política de Privacidade e Política de Reembolso aceitos pelo comprador. O desenvolvedor permanece como vendedor direto no Stripe (responsável por configuração fiscal/VAT, preços, suporte funcional e estornos no Stripe Dashboard), enquanto o Nexus opera a ponte de checkout, emissão de licença e entrega de credenciais. Webhooks do Stripe para reembolso (`charge.refunded`) e disputa (`charge.dispute.created`/`closed`) atualizam a licença automaticamente: estornos totais em compras únicas ou assinaturas rebaixam a chave para `Demo` (preservando a mesma chave para recompra futura) e disputas sincronizam o estado da licença na abertura e no desfecho. Veja [Guia Legal para Tenants](../TENANT_LEGAL_GUIDE.md).
