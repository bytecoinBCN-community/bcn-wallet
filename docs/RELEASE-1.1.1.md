# BCN Wallet 1.1.1

## Fix: wallets stuck on bcndev's nodes

On 2026-11-29 the two official bcndev nodes answer ordinary JSON-RPC but refuse the calls walletd uses to sync:

| Node | Answer to walletd's sync | walletd showed |
| --- | --- | --- |
| node01.bytecoin.org:8091 | `sync_mem_pool`: "Error Authorization Required" | `CONNECTION_HTTP_FAILED` |
| node02.bytecoin.org:8091 | `sync_blocks`, `sync_mem_pool`: "Method not found" | `INCOMPATIBLE_DAEMON_VERSION` |

The automatic node choice only checked `get_status` and a block hash, so it could pick these nodes, and the overview showed walletd's raw error code.

- **Node check** now also sends walletd's own two sync requests to `/binary_rpc` (captured from walletd 3.5.1, read up to the JSON head only). A node that refuses them is marked "does not serve wallets" in Settings → Connection and is never chosen automatically. Block-hash checks still use such nodes.
- **Plain words instead of codes:** the overview says which node has which problem, that the funds are safe, and either that the wallet switches nodes itself (Automatic) or where to pick another node.
- **Faster failover:** in Automatic mode a node that refuses sync is left after 15 s instead of 90 s.
