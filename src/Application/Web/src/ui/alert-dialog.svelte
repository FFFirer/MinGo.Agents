<script>
  import { AlertDialog } from "bits-ui";
  import { confirmation, finishConfirmation } from "../notifications.js";
</script>

<AlertDialog.Root open={$confirmation !== null} onOpenChange={open => { if (!open) finishConfirmation(false); }}>
  <AlertDialog.Portal>
    <AlertDialog.Overlay class="fixed inset-0 z-50 bg-black/50" />
    <AlertDialog.Content class="confirmation-panel fixed top-1/2 left-1/2 z-50 w-[min(28rem,calc(100%-2rem))] -translate-x-1/2 -translate-y-1/2 rounded-xl p-6 shadow-xl">
      <AlertDialog.Title>{$confirmation?.title}</AlertDialog.Title>
      <AlertDialog.Description>{$confirmation?.description}</AlertDialog.Description>
      <div class="mt-5 flex justify-end gap-2">
        <AlertDialog.Cancel>取消</AlertDialog.Cancel>
        <AlertDialog.Action class="danger-action" onclick={() => finishConfirmation(true)}> {$confirmation?.action} </AlertDialog.Action>
      </div>
    </AlertDialog.Content>
  </AlertDialog.Portal>
</AlertDialog.Root>
