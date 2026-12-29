import { Signal, signal } from '@angular/core';
import { FieldState } from '@angular/forms/signals';
import { messageOf } from '../core/api';

interface Submission {
  error: Signal<string>;
  // Sin mencionar el modelo, para que form() lo deduzca de su primer parámetro.
  submission: {
    action: () => Promise<undefined>;
    onInvalid: (form: () => Pick<FieldState<unknown>, 'errorSummary'>) => void;
  };
}

/**
 * Opciones de un formulario que se envía con action. El error del servidor va en error y no entre
 * los del formulario: allí lo dejaría inválido y no se podría reintentar sin cambiar algo antes.
 */
export function submission(action: () => Promise<unknown>): Submission {
  const error = signal('');
  return {
    error: error.asReadonly(),
    submission: {
      action: async () => {
        error.set('');
        try {
          await action();
        } catch (e) {
          error.set(messageOf(e));
        }
        return undefined;
      },
      onInvalid: (form) => {
        error.set('');
        form().errorSummary()[0]?.fieldTree().focusBoundControl();
      },
    },
  };
}
