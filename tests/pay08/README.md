# PAY-08 | Laboratório local da PaymentsAPI

Execute na raiz de FCG.PaymentsAPI com PowerShell 7, SDK .NET compatível com net8.0 e Docker Desktop Linux (contexto local desktop-linux no Windows). O Docker pode baixar as imagens públicas. Não é preciso instalar Python, AWS CLI ou configurar perfil AWS.

```powershell
dotnet restore FCG.Payments.sln -m:1
dotnet build FCG.Payments.sln --no-restore -m:1
.\tests\FCG.Payments.IntegrationTests\Run-PostgresTests.ps1
.\tests\pay08\Pay08.ps1 Verify
```

O script PostgreSQL executa a suíte existente em um contêiner separado. Verify publica o binário local em src/FCG.Payments.Api/bin/Pay08, cria um projeto Compose aleatório, provisiona Moto e executa o fluxo completo. O bloco finally encerra esse projeto, mesmo em falha. Evite execuções simultâneas durante o publish porque a pasta de saída é compartilhada.

## Uso manual

```powershell
$s = '.\tests\pay08\Pay08.ps1'
& $s Start
# Copie o identificador da linha Ready
$p = Read-Host 'Projeto PAY-08'
& $s Send -Project $p -Kind approved -Tag caso1
& $s Send -Project $p -Kind approved -Tag caso1
& $s Send -Project $p -Kind rejected -Tag caso2
& $s Send -Project $p -Kind invalid -Tag caso3
Start-Sleep -Seconds 22
& $s Inspect -Project $p
& $s Stop -Project $p
```

O par Kind e Tag determina IDs repetíveis. Repita o par para testar duplicidade. Uma nova Tag gera outro pedido. Inspect consulta o banco e atributos das filas. Recebe até dez mensagens de cada fila de resultados e DLQ, tornando-as invisíveis por um segundo e incrementando sua contagem de recebimentos. Não exclui mensagens. Repita se a entrega ainda estiver em andamento. Apenas a API lê a fila de origem. Stop verifica a identificação da rede antes de encerrar o projeto. Banco e filas são efêmeros.

## Topologia e isolamento

```text
Moto SNS OrderPlacedEvent -> pay08-orders -> PaymentsAPI -> PostgreSQL 16 / Outbox
                                |                               |
                         pay08-orders-dlq             SNS PaymentProcessedEvent
                                                                |
                                                          pay08-results
```

- Moto Server 5.1.17 e Boto3 da imagem. Região us-east-1 e conta fictícia 123456789012.
- Rede interna sem portas publicadas, proxies externos desabilitados, sem montagem de perfis, credenciais de teste e metadados EC2 desabilitados. AWS_ENDPOINT_URL, AWS_ENDPOINT_URL_SNS e AWS_ENDPOINT_URL_SQS apontam para http://moto:5000. O auxiliar exige esses valores e passa o endpoint explicitamente. Não execute o auxiliar fora do contêiner.
- O Compose exclusivo habilita AWS e SQS e desabilita RabbitMQ somente no processo de teste. A API aplica as migrations existentes em Development ao banco pay08 em tmpfs.
- Ambas as assinaturas usam RawMessageDelivery=true. Fila de origem e resultados com retenção de 345600 s (4 dias), DLQ com 1209600 s (14 dias). Visibility timeout de 3 s, long polling de 1 s e maxReceiveCount=5. Valores acelerados para teste.
- Verify remove temporariamente apenas o tópico local de resultados, aguarda falha registrada e PublishedAt nulo, para a API, recria tópico e assinatura e reinicia a API. Confere o mesmo EventId de saída, mais tentativas e PublishedAt preenchido. O EventId do pedido pertence à Inbox. A correlação atravessa o fluxo.
- O caso inválido usa price=0. Verify exige cinco avisos do consumidor com o mesmo EventId, fila de origem vazia e o evento original na DLQ. O auxiliar não envia para a DLQ nem configura um consumidor nela.

## Reprocessamento controlado da DLQ

1. Em uma sessão Start, identifique o projeto e o evento via Inspect. Registre o motivo, EventId, CorrelationId e OrderId. Verifique Inbox, pagamento e Outbox antes de autorizar qualquer repetição.
2. Corrija e valide a causa em outro cenário isolado. O exemplo com preço zero deve permanecer na DLQ enquanto os dados forem inválidos. Não invente o preço. Divergências exigem alinhamento com Catalog. Uma mudança de conteúdo exige uma decisão explícita sobre versão e identidade.
3. Somente com autorização e causa resolvida, receba uma mensagem específica da DLQ pelo cliente local do contêiner, com visibilidade suficiente para revisão. Confira a identidade antes de agir. Para falha operacional com corpo válido, use o mesmo corpo e identificadores em uma única chamada send_message para pay08-orders. Não republique no tópico para evitar afetar outros assinantes.
4. Verifique a confirmação do envio, o pagamento terminal, a tentativa única, a Inbox e o resultado confirmado na Outbox e em pay08-results. Só então exclua a cópia da DLQ com o ReceiptHandle do recebimento vigente. Se houver falha ou ambiguidade, mantenha a cópia e reconcilie os registros antes de repetir.
5. Registre evidências e encerre o projeto quando a investigação terminar. O laboratório não faz replay automático.

## Evidências de uma execução de Verify

Projeto temporário `pay08a4df649bc09d4cd1ae4708600e6795c5`. Os IDs de saída são gerados novamente em cada ambiente.

| Caso | EventId de entrada | EventId de saída | CorrelationId | Despachos |
|---|---|---|---|---|
| Approved | 80ba6d19-591a-5c2d-86b3-718a67734860 | ddf8fbf5-3067-4b75-a644-3cfb46501ba3 | 66c24da4-2514-5bfb-b3e1-a660f75c45f3 | 2 |
| Rejected | 111e5c15-cc60-5f67-9052-79f2fc623803 | 4009597a-a376-468e-9606-242812fe54ce | b036b1f7-ecb7-5861-a6f8-c66589922139 | 1 |

O resultado aprovado permaneceu pendente após a primeira tentativa e foi confirmado com o mesmo ID na segunda. O pedido duplicado gerou o log DuplicateEvent. Totais finais de dois pagamentos, duas tentativas financeiras, duas entradas de Inbox e duas de Outbox. A fila temporária recebeu dois objetos JSON com 11 campos camelCase e amount numérico. O evento inválido `e04e4918-9af3-5035-9877-b91da1589068` chegou à DLQ após cinco recebimentos registrados pela API.

## Limites

A execução testa a API e o PostgreSQL reais contra SNS/SQS emulados. Não comprova permissões IAM, políticas de fila entre contas, KMS, latência, retenção ao longo de dias, limites de produção ou compatibilidade com consumidores externos. A fila de resultados é uma sonda temporária. A leitura dos atributos confirma a configuração de retenção, sem esperar a expiração. A homologação AWS permanece separada.
