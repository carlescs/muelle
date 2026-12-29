import { Role } from '../core/models';

export const ROLE_NAMES: Record<Role, string> = {
  viewer: 'Lector',
  operator: 'Operador',
  admin: 'Administrador',
};

export const ROLES = Object.entries(ROLE_NAMES) as [Role, string][];
